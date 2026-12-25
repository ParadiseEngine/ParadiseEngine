using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>What the device was created with: each optional feature is on only when the device offers it and the
/// options did not disable it.</summary>
internal sealed class DeviceFeatures
{
    public bool MultiDrawIndirect;
    public bool IndirectFirstInstance;
    public bool DrawIndirectCount;
    public bool Bindless;
    public bool AsyncCompute;
    public bool AccelerationStructures;
    public bool RayQuery;
    public bool RayTracingPipeline;
    public bool MeshShaders;
    public bool TaskShaders;
    public bool Subgroups;
    public uint SubgroupSize;
    public bool Int64Atomics;
    public bool Timestamps;
    public bool DebugLabels;
    public bool BufferDeviceAddress;
    public bool SamplerAnisotropy;
    // VK_EXT_pipeline_creation_feedback, core in 1.3: whether a pipeline came from the application's cache.
    public bool PipelineCreationFeedback;
    public TextureCompressionFormats Compression;
    public uint ShaderGroupHandleSize;
    public uint ShaderGroupHandleAlignment;
    public uint ShaderGroupBaseAlignment;
    public uint MaxRayRecursionDepth;
    public uint MinAccelerationStructureScratchOffsetAlignment;
}

/// <summary>Owns the instance, physical and logical device, queues and memory allocator.</summary>
/// <remarks>Requires dynamic rendering, synchronization2 and timeline semaphores: Vulkan 1.3, or Vulkan 1.2 with
/// <c>VK_KHR_dynamic_rendering</c> and <c>VK_KHR_synchronization2</c>, which is what Mesa's Dozen offers under WSL2.
/// Every other feature is negotiated and reported through <see cref="Features"/>.</remarks>
internal sealed unsafe class VulkanDevice : IDisposable
{
    private static readonly object s_loaderGate = new();
    private static VkResult s_loaderResult = VkResult.NotReady;

    private readonly VkDebugUtilsMessengerEXT _messenger;
    private GCHandle _validationHandle;
    private bool _disposed;

    public VkInstance Instance { get; }
    public VkInstanceApi InstanceApi { get; }
    public VkPhysicalDevice PhysicalDevice { get; }
    public VkDevice Device { get; }
    public VkDeviceApi Api { get; }
    public VmaAllocator Allocator { get; }
    public VkQueue GraphicsQueue { get; }
    public uint GraphicsFamily { get; }
    public VkQueue ComputeQueue { get; }
    public uint ComputeFamily { get; }
    public DeviceFeatures Features { get; }
    public VkPhysicalDeviceLimits Limits { get; }
    public string Name { get; }
    public VkPhysicalDeviceType DeviceType { get; }

    /// <summary>The driver's name and version (<c>VkPhysicalDeviceDriverProperties</c>), such as <c>Dozen, Mesa 25.1.0</c>.</summary>
    public string Driver { get; private init; } = "";

    /// <summary>The device as <see cref="IRenderer.Adapter"/> reports it.</summary>
    public GpuAdapterInfo Adapter => _adapter ??= Describe(Name, Driver, DeviceType);

    private GpuAdapterInfo? _adapter;

    /// <summary>What Vulkan says of a physical device, in the backend's own terms.</summary>
    internal static GpuAdapterInfo Describe(string name, string driver, VkPhysicalDeviceType type) =>
        new("Vulkan", name, driver, type switch
        {
            VkPhysicalDeviceType.DiscreteGpu => GpuAdapterType.Discrete,
            VkPhysicalDeviceType.IntegratedGpu => GpuAdapterType.Integrated,
            VkPhysicalDeviceType.VirtualGpu => GpuAdapterType.Virtual,
            VkPhysicalDeviceType.Cpu => GpuAdapterType.Cpu,
            _ => GpuAdapterType.Unknown,
        });
    public float TimestampPeriod { get; }

    /// <summary>The bits of a graphics-queue timestamp that count, from the least significant: 36 to 64 where the
    /// queue writes timestamps; above them the value wraps.</summary>
    public uint GraphicsTimestampBits { get; private init; }
    public ValidationLog Validation { get; }
    public bool ValidationEnabled { get; }
    public VkFormat DepthStencilFormat { get; }
    public VkSurfaceKHR Surface { get; }

    /// <summary>Whether the device runs Vulkan 1.3; otherwise 1.2 with the dynamic rendering and synchronization2
    /// extensions, whose entry points the wrappers below call instead.</summary>
    public bool Core13 { get; }

    private VulkanDevice(VkInstance instance, VkInstanceApi instanceApi, VkDebugUtilsMessengerEXT messenger, GCHandle validationHandle,
        ValidationLog validation, bool validationEnabled, VkSurfaceKHR surface, VkPhysicalDevice physicalDevice, VkDevice device,
        VkDeviceApi api, VmaAllocator allocator, uint graphicsFamily, uint computeFamily, DeviceFeatures features,
        VkPhysicalDeviceLimits limits, string name, VkPhysicalDeviceType type, float timestampPeriod, VkFormat depthStencilFormat, bool core13)
    {
        Core13 = core13;
        Instance = instance;
        InstanceApi = instanceApi;
        _messenger = messenger;
        _validationHandle = validationHandle;
        Validation = validation;
        ValidationEnabled = validationEnabled;
        Surface = surface;
        PhysicalDevice = physicalDevice;
        Device = device;
        Api = api;
        Allocator = allocator;
        GraphicsFamily = graphicsFamily;
        ComputeFamily = computeFamily;
        Features = features;
        Limits = limits;
        Name = name;
        DeviceType = type;
        TimestampPeriod = timestampPeriod;
        DepthStencilFormat = depthStencilFormat;
        api.vkGetDeviceQueue(graphicsFamily, 0, out var graphics);
        GraphicsQueue = graphics;
        if (computeFamily == graphicsFamily)
        {
            ComputeQueue = graphics;
        }
        else
        {
            api.vkGetDeviceQueue(computeFamily, 0, out var compute);
            ComputeQueue = compute;
        }
    }

    public bool HasAsyncCompute => ComputeFamily != GraphicsFamily;

    public void CmdPipelineBarrier2(VkCommandBuffer cmd, VkDependencyInfo* dependency)
    {
        if (Core13) Api.vkCmdPipelineBarrier2(cmd, dependency);
        else Api.vkCmdPipelineBarrier2KHR(cmd, dependency);
    }

    public VkResult QueueSubmit2(VkQueue queue, uint count, VkSubmitInfo2* submits, VkFence fence) =>
        Core13 ? Api.vkQueueSubmit2(queue, count, submits, fence) : Api.vkQueueSubmit2KHR(queue, count, submits, fence);

    public void CmdBeginRendering(VkCommandBuffer cmd, VkRenderingInfo* rendering)
    {
        if (Core13) Api.vkCmdBeginRendering(cmd, rendering);
        else Api.vkCmdBeginRenderingKHR(cmd, rendering);
    }

    public void CmdEndRendering(VkCommandBuffer cmd)
    {
        if (Core13) Api.vkCmdEndRendering(cmd);
        else Api.vkCmdEndRenderingKHR(cmd);
    }

    public void CmdWriteTimestamp2(VkCommandBuffer cmd, VkPipelineStageFlags2 stage, VkQueryPool pool, uint query)
    {
        if (Core13) Api.vkCmdWriteTimestamp2(cmd, stage, pool, query);
        else Api.vkCmdWriteTimestamp2KHR(cmd, stage, pool, query);
    }

    /// <summary>Loads the Vulkan loader once per process.</summary>
    /// <exception cref="VulkanUnavailableException">No loader library is installed.</exception>
    public static void EnsureLoader()
    {
        lock (s_loaderGate)
        {
            if (s_loaderResult == VkResult.NotReady)
            {
                try
                {
                    s_loaderResult = vkInitialize();
                }
                catch (DllNotFoundException)
                {
                    s_loaderResult = VkResult.ErrorInitializationFailed;
                }
            }
            if (s_loaderResult != VkResult.Success)
                throw new VulkanUnavailableException("The Vulkan loader (vulkan-1.dll, libvulkan.so.1 or libMoltenVK.dylib) could not be loaded.");
        }
    }

    /// <param name="createSurface">Creates the window surface once the instance exists, or null for a headless device.</param>
    public static VulkanDevice Create(VulkanRendererOptions options, Func<VkInstanceApi, VkSurfaceKHR>? createSurface, ILogger logger)
    {
        EnsureLoader();
        var loaderVersion = vkEnumerateInstanceVersion();
        if (loaderVersion < VkVersion.Version_1_2)
            throw new VulkanUnavailableException($"The Vulkan loader supports only {loaderVersion}; 1.2 or later is required.");
        var instanceVersion = loaderVersion >= VkVersion.Version_1_3 && !options.LimitToVulkan12 ? VkVersion.Version_1_3 : VkVersion.Version_1_2;

        var availableExtensions = InstanceExtensions();
        var extensions = new List<string>();
        foreach (var name in (ReadOnlySpan<string>)["VK_KHR_surface", "VK_KHR_win32_surface", "VK_KHR_xlib_surface", "VK_KHR_xcb_surface",
                     "VK_KHR_wayland_surface", "VK_EXT_metal_surface", "VK_EXT_debug_utils", "VK_KHR_portability_enumeration"])
        {
            if (availableExtensions.Contains(name)) extensions.Add(name);
        }

        var layers = new List<string>();
        if (options.Validation)
        {
            if (!InstanceLayers().Contains("VK_LAYER_KHRONOS_validation"))
                throw new InvalidOperationException(
                    "Vulkan validation was requested but VK_LAYER_KHRONOS_validation is not installed. Install the Vulkan SDK or the " +
                    "Khronos validation layer (VK_ADD_LAYER_PATH), or turn PARADISE_VULKAN_VALIDATION off.");
            layers.Add("VK_LAYER_KHRONOS_validation");
        }

        var debugUtils = extensions.Contains("VK_EXT_debug_utils");
        var validation = new ValidationLog(logger);
        var validationHandle = GCHandle.Alloc(validation);
        VkInstance instance = default;
        VkInstanceApi? instanceApi = null;
        VkDebugUtilsMessengerEXT messenger = default;
        VkSurfaceKHR surface = default;
        try
        {
            var appName = NativeStrings.Allocate("Paradise");
            using var layerNames = new NativeStrings(layers);
            using var extensionNames = new NativeStrings(extensions);
            try
            {
                var app = new VkApplicationInfo
                {
                    pApplicationName = appName,
                    applicationVersion = new VkVersion(1, 0, 0),
                    pEngineName = appName,
                    engineVersion = new VkVersion(1, 0, 0),
                    apiVersion = instanceVersion,
                };
                var messengerInfo = new VkDebugUtilsMessengerCreateInfoEXT
                {
                    messageSeverity = VkDebugUtilsMessageSeverityFlagsEXT.Error | VkDebugUtilsMessageSeverityFlagsEXT.Warning,
                    messageType = VkDebugUtilsMessageTypeFlagsEXT.General | VkDebugUtilsMessageTypeFlagsEXT.Validation | VkDebugUtilsMessageTypeFlagsEXT.Performance,
                    pfnUserCallback = &ValidationLog.Callback,
                    pUserData = (void*)GCHandle.ToIntPtr(validationHandle),
                };
                var info = new VkInstanceCreateInfo
                {
                    pApplicationInfo = &app,
                    enabledLayerCount = layerNames.Count,
                    ppEnabledLayerNames = layerNames.Pointers,
                    enabledExtensionCount = extensionNames.Count,
                    ppEnabledExtensionNames = extensionNames.Pointers,
                    flags = extensions.Contains("VK_KHR_portability_enumeration") ? VkInstanceCreateFlags.EnumeratePortabilityKHR : VkInstanceCreateFlags.None,
                    pNext = debugUtils ? &messengerInfo : null,
                };
                var result = vkCreateInstance(&info, null, out instance);
                if (result != VkResult.Success)
                    throw new VulkanUnavailableException($"vkCreateInstance failed: {result}.");
                instanceApi = GetApi(instance);
                if (debugUtils) instanceApi.vkCreateDebugUtilsMessengerEXT(&messengerInfo, out messenger).CheckResult();
            }
            finally
            {
                NativeMemory.Free(appName);
            }

            if (createSurface is not null) surface = createSurface(instanceApi);
            return CreateDevice(options, instance, instanceApi, messenger, validationHandle, validation, surface, debugUtils, instanceVersion);
        }
        catch
        {
            if (instanceApi is not null)
            {
                if (surface.IsNotNull) instanceApi.vkDestroySurfaceKHR(surface);
                if (messenger.IsNotNull) instanceApi.vkDestroyDebugUtilsMessengerEXT(messenger);
                instanceApi.vkDestroyInstance();
            }
            validationHandle.Free();
            throw;
        }
    }

    private static VulkanDevice CreateDevice(VulkanRendererOptions options, VkInstance instance, VkInstanceApi api,
        VkDebugUtilsMessengerEXT messenger, GCHandle validationHandle, ValidationLog validation, VkSurfaceKHR surface, bool debugUtils,
        VkVersion instanceVersion)
    {
        var devices = VulkanEnumeration.Read<VkPhysicalDevice>((count, items) => api.vkEnumeratePhysicalDevices(count, items));
        if (devices.Length == 0) throw new VulkanUnavailableException("No Vulkan physical device is available.");

        VkPhysicalDevice chosen = default;
        var chosenScore = -1;
        var chosenFamily = 0u;
        var chosenCore13 = false;
        var rejected = new List<string>();
        foreach (var candidate in devices)
        {
            api.vkGetPhysicalDeviceProperties(candidate, out var properties);
            var name = NativeStrings.Read(properties.deviceName);
            if (!string.IsNullOrEmpty(options.DeviceName) && !name.Contains(options.DeviceName, StringComparison.OrdinalIgnoreCase))
            {
                rejected.Add($"{name}: not '{options.DeviceName}'");
                continue;
            }
            if (properties.apiVersion < VkVersion.Version_1_2)
            {
                rejected.Add($"{name}: Vulkan {properties.apiVersion}");
                continue;
            }
            var core13 = properties.apiVersion >= VkVersion.Version_1_3 && instanceVersion >= VkVersion.Version_1_3;
            if (!core13)
            {
                var extensions = DeviceExtensions(api, candidate);
                if (!extensions.Contains("VK_KHR_dynamic_rendering") || !extensions.Contains("VK_KHR_synchronization2"))
                {
                    rejected.Add($"{name}: Vulkan {properties.apiVersion} without VK_KHR_dynamic_rendering and VK_KHR_synchronization2");
                    continue;
                }
            }
            var v12 = new VkPhysicalDeviceVulkan12Features();
            var v13 = new VkPhysicalDeviceVulkan13Features { pNext = &v12 };
            var dynamicRendering = new VkPhysicalDeviceDynamicRenderingFeatures { pNext = &v12 };
            var synchronization2 = new VkPhysicalDeviceSynchronization2Features { pNext = &dynamicRendering };
            var features2 = new VkPhysicalDeviceFeatures2 { pNext = core13 ? &v13 : &synchronization2 };
            api.vkGetPhysicalDeviceFeatures2(candidate, &features2);
            var required = core13
                ? v13.dynamicRendering && v13.synchronization2
                : dynamicRendering.dynamicRendering && synchronization2.synchronization2;
            if (!required || !v12.timelineSemaphore)
            {
                rejected.Add($"{name}: no dynamic rendering, synchronization2 or timeline semaphores");
                continue;
            }
            if (GraphicsFamilyOf(api, candidate, surface) is not { } family)
            {
                rejected.Add($"{name}: no graphics queue that can present");
                continue;
            }
            // The device type decides; between two of a type, the one with Vulkan 1.3.
            var score = 2 * properties.deviceType switch
            {
                VkPhysicalDeviceType.DiscreteGpu => 4,
                VkPhysicalDeviceType.IntegratedGpu => 3,
                VkPhysicalDeviceType.VirtualGpu => 2,
                VkPhysicalDeviceType.Cpu => 1,
                _ => 0,
            } + (core13 ? 1 : 0);
            if (score > chosenScore)
            {
                chosen = candidate;
                chosenScore = score;
                chosenFamily = family;
                chosenCore13 = core13;
            }
        }
        if (chosen.IsNull)
            throw new VulkanUnavailableException(
                "No device with Vulkan 1.3, or 1.2 with dynamic rendering and synchronization2, qualifies: " + string.Join("; ", rejected));

        return CreateLogicalDevice(options, instance, api, messenger, validationHandle, validation, surface, chosen, chosenFamily, debugUtils,
            chosenCore13);
    }

    private static uint? GraphicsFamilyOf(VkInstanceApi api, VkPhysicalDevice device, VkSurfaceKHR surface)
    {
        var families = QueueFamilies(api, device);
        for (var i = 0u; i < families.Length; i++)
        {
            const VkQueueFlags required = VkQueueFlags.Graphics | VkQueueFlags.Compute;
            if ((families[i].queueFlags & required) != required) continue;
            if (surface.IsNotNull)
            {
                api.vkGetPhysicalDeviceSurfaceSupportKHR(device, i, surface, out var present);
                if (!present) continue;
            }
            return i;
        }
        return null;
    }

    private static VulkanDevice CreateLogicalDevice(VulkanRendererOptions options, VkInstance instance, VkInstanceApi api,
        VkDebugUtilsMessengerEXT messenger, GCHandle validationHandle, ValidationLog validation, VkSurfaceKHR surface,
        VkPhysicalDevice physical, uint graphicsFamily, bool debugUtils, bool core13)
    {
        var disabled = options.DisabledFeatures;
        api.vkGetPhysicalDeviceProperties(physical, out var properties);
        var deviceExtensions = DeviceExtensions(api, physical);
        bool Has(string extension) => deviceExtensions.Contains(extension);

        var rayTracingProperties = new VkPhysicalDeviceRayTracingPipelinePropertiesKHR();
        var accelerationProperties = new VkPhysicalDeviceAccelerationStructurePropertiesKHR();
        // Core in Vulkan 1.2, which every device the backend accepts has.
        var driverProperties = new VkPhysicalDeviceDriverProperties();
        var v11Properties = new VkPhysicalDeviceVulkan11Properties { pNext = &driverProperties };
        var properties2 = new VkPhysicalDeviceProperties2 { pNext = &v11Properties };
        if (Has("VK_KHR_ray_tracing_pipeline"))
        {
            rayTracingProperties.pNext = properties2.pNext;
            properties2.pNext = &rayTracingProperties;
        }
        if (Has("VK_KHR_acceleration_structure"))
        {
            accelerationProperties.pNext = properties2.pNext;
            properties2.pNext = &accelerationProperties;
        }
        api.vkGetPhysicalDeviceProperties2(physical, &properties2);
        var driverName = NativeStrings.Read(driverProperties.driverName);
        var driverInfo = NativeStrings.Read(driverProperties.driverInfo);
        var driver = driverInfo.Length > 0 && driverName.Length > 0 ? $"{driverName}, {driverInfo}" : driverName + driverInfo;

        var query11 = new VkPhysicalDeviceVulkan11Features();
        var query12 = new VkPhysicalDeviceVulkan12Features { pNext = &query11 };
        var query13 = new VkPhysicalDeviceVulkan13Features { pNext = &query12 };
        var queryAs = new VkPhysicalDeviceAccelerationStructureFeaturesKHR();
        var queryRq = new VkPhysicalDeviceRayQueryFeaturesKHR();
        var queryRt = new VkPhysicalDeviceRayTracingPipelineFeaturesKHR();
        var queryMesh = new VkPhysicalDeviceMeshShaderFeaturesEXT();
        // A Vulkan 1.2 device knows no 1.3 structure; there query13 stays zeroed and only optional features read it.
        var query = new VkPhysicalDeviceFeatures2 { pNext = core13 ? &query13 : &query12 };
        if (Has("VK_KHR_acceleration_structure")) { queryAs.pNext = query.pNext; query.pNext = &queryAs; }
        if (Has("VK_KHR_ray_query")) { queryRq.pNext = query.pNext; query.pNext = &queryRq; }
        if (Has("VK_KHR_ray_tracing_pipeline")) { queryRt.pNext = query.pNext; query.pNext = &queryRt; }
        if (Has("VK_EXT_mesh_shader")) { queryMesh.pNext = query.pNext; query.pNext = &queryMesh; }
        api.vkGetPhysicalDeviceFeatures2(physical, &query);
        var core = query.features;

        var features = new DeviceFeatures
        {
            MultiDrawIndirect = core.multiDrawIndirect && !disabled.HasFlag(VulkanFeatures.MultiDrawIndirect),
            IndirectFirstInstance = core.drawIndirectFirstInstance,
            DrawIndirectCount = query12.drawIndirectCount && !disabled.HasFlag(VulkanFeatures.MultiDrawIndirectCount),
            SamplerAnisotropy = core.samplerAnisotropy,
            Int64Atomics = core.shaderInt64 && query12.shaderBufferInt64Atomics && !disabled.HasFlag(VulkanFeatures.Int64Atomics),
            BufferDeviceAddress = query12.bufferDeviceAddress,
            DebugLabels = debugUtils && !disabled.HasFlag(VulkanFeatures.DebugLabels),
        };
        features.Bindless = query12.descriptorIndexing && query12.runtimeDescriptorArray && query12.descriptorBindingPartiallyBound
            && query12.descriptorBindingVariableDescriptorCount && query12.shaderSampledImageArrayNonUniformIndexing
            && query12.descriptorBindingSampledImageUpdateAfterBind && !disabled.HasFlag(VulkanFeatures.Bindless);
        if (core.textureCompressionBC) features.Compression |= TextureCompressionFormats.Bc;
        if (core.textureCompressionETC2) features.Compression |= TextureCompressionFormats.Etc2;
        if (core.textureCompressionASTC_LDR) features.Compression |= TextureCompressionFormats.Astc;
        const VkSubgroupFeatureFlags subgroupOps = VkSubgroupFeatureFlags.Basic | VkSubgroupFeatureFlags.Vote | VkSubgroupFeatureFlags.Arithmetic
            | VkSubgroupFeatureFlags.Ballot | VkSubgroupFeatureFlags.Shuffle;
        features.Subgroups = (v11Properties.subgroupSupportedOperations & subgroupOps) == subgroupOps
            && (v11Properties.subgroupSupportedStages & VkShaderStageFlags.Compute) != 0 && !disabled.HasFlag(VulkanFeatures.Subgroups);
        features.SubgroupSize = features.Subgroups ? v11Properties.subgroupSize : 0;

        var accelerationStructures = Has("VK_KHR_acceleration_structure") && Has("VK_KHR_deferred_host_operations")
            && queryAs.accelerationStructure && features.BufferDeviceAddress;
        features.RayQuery = accelerationStructures && Has("VK_KHR_ray_query") && queryRq.rayQuery && !disabled.HasFlag(VulkanFeatures.RayQuery);
        features.RayTracingPipeline = accelerationStructures && Has("VK_KHR_ray_tracing_pipeline") && queryRt.rayTracingPipeline
            && !disabled.HasFlag(VulkanFeatures.RayTracingPipeline);
        features.AccelerationStructures = features.RayQuery || features.RayTracingPipeline;
        features.MeshShaders = Has("VK_EXT_mesh_shader") && queryMesh.meshShader && !disabled.HasFlag(VulkanFeatures.MeshShaders);
        features.TaskShaders = features.MeshShaders && queryMesh.taskShader;
        features.PipelineCreationFeedback = core13 || Has("VK_EXT_pipeline_creation_feedback");
        features.ShaderGroupHandleSize = rayTracingProperties.shaderGroupHandleSize;
        features.ShaderGroupHandleAlignment = rayTracingProperties.shaderGroupHandleAlignment;
        features.ShaderGroupBaseAlignment = rayTracingProperties.shaderGroupBaseAlignment;
        features.MaxRayRecursionDepth = rayTracingProperties.maxRayRecursionDepth;
        features.MinAccelerationStructureScratchOffsetAlignment = Math.Max(1u, accelerationProperties.minAccelerationStructureScratchOffsetAlignment);

        var families = QueueFamilies(api, physical);
        var computeFamily = graphicsFamily;
        if (!disabled.HasFlag(VulkanFeatures.AsyncCompute))
        {
            for (var i = 0u; i < families.Length; i++)
            {
                if ((families[i].queueFlags & VkQueueFlags.Compute) != 0 && (families[i].queueFlags & VkQueueFlags.Graphics) == 0
                    && families[i].timestampValidBits > 0)
                {
                    computeFamily = i;
                    break;
                }
            }
        }
        features.AsyncCompute = computeFamily != graphicsFamily;
        features.Timestamps = families[graphicsFamily].timestampValidBits > 0 && properties.limits.timestampPeriod > 0
            && !disabled.HasFlag(VulkanFeatures.Timestamps);

        var enable11 = new VkPhysicalDeviceVulkan11Features { shaderDrawParameters = query11.shaderDrawParameters };
        var enable12 = new VkPhysicalDeviceVulkan12Features
        {
            pNext = &enable11,
            timelineSemaphore = true,
            drawIndirectCount = features.DrawIndirectCount,
            bufferDeviceAddress = features.BufferDeviceAddress,
            shaderBufferInt64Atomics = features.Int64Atomics,
            shaderSharedInt64Atomics = features.Int64Atomics && query12.shaderSharedInt64Atomics,
            descriptorIndexing = features.Bindless,
            runtimeDescriptorArray = features.Bindless,
            descriptorBindingPartiallyBound = features.Bindless,
            descriptorBindingVariableDescriptorCount = features.Bindless,
            shaderSampledImageArrayNonUniformIndexing = features.Bindless,
            shaderStorageBufferArrayNonUniformIndexing = features.Bindless && query12.shaderStorageBufferArrayNonUniformIndexing,
            descriptorBindingSampledImageUpdateAfterBind = features.Bindless,
            descriptorBindingStorageBufferUpdateAfterBind = features.Bindless && query12.descriptorBindingStorageBufferUpdateAfterBind,
            descriptorBindingUpdateUnusedWhilePending = features.Bindless && query12.descriptorBindingUpdateUnusedWhilePending,
            hostQueryReset = query12.hostQueryReset,
            scalarBlockLayout = query12.scalarBlockLayout,
            shaderOutputLayer = query12.shaderOutputLayer,
            shaderOutputViewportIndex = query12.shaderOutputViewportIndex,
            vulkanMemoryModel = query12.vulkanMemoryModel,
            vulkanMemoryModelDeviceScope = query12.vulkanMemoryModelDeviceScope,
        };
        var enable13 = new VkPhysicalDeviceVulkan13Features
        {
            pNext = &enable12,
            dynamicRendering = true,
            synchronization2 = true,
            maintenance4 = query13.maintenance4,
            shaderDemoteToHelperInvocation = query13.shaderDemoteToHelperInvocation,
            shaderTerminateInvocation = query13.shaderTerminateInvocation,
            subgroupSizeControl = query13.subgroupSizeControl,
            computeFullSubgroups = query13.computeFullSubgroups,
            shaderZeroInitializeWorkgroupMemory = query13.shaderZeroInitializeWorkgroupMemory,
        };
        var enableDynamicRendering = new VkPhysicalDeviceDynamicRenderingFeatures { pNext = &enable12, dynamicRendering = true };
        var enableSynchronization2 = new VkPhysicalDeviceSynchronization2Features { pNext = &enableDynamicRendering, synchronization2 = true };
        var enableAs = new VkPhysicalDeviceAccelerationStructureFeaturesKHR { accelerationStructure = true };
        var enableRq = new VkPhysicalDeviceRayQueryFeaturesKHR { rayQuery = true };
        var enableRt = new VkPhysicalDeviceRayTracingPipelineFeaturesKHR { rayTracingPipeline = true };
        var enableMesh = new VkPhysicalDeviceMeshShaderFeaturesEXT { meshShader = true, taskShader = features.TaskShaders };
        var enable = new VkPhysicalDeviceFeatures2
        {
            pNext = core13 ? &enable13 : &enableSynchronization2,
            features = new VkPhysicalDeviceFeatures
            {
                multiDrawIndirect = core.multiDrawIndirect,
                drawIndirectFirstInstance = core.drawIndirectFirstInstance,
                samplerAnisotropy = core.samplerAnisotropy,
                textureCompressionBC = core.textureCompressionBC,
                textureCompressionETC2 = core.textureCompressionETC2,
                textureCompressionASTC_LDR = core.textureCompressionASTC_LDR,
                shaderInt64 = core.shaderInt64,
                shaderInt16 = core.shaderInt16,
                fragmentStoresAndAtomics = core.fragmentStoresAndAtomics,
                vertexPipelineStoresAndAtomics = core.vertexPipelineStoresAndAtomics,
                independentBlend = core.independentBlend,
                imageCubeArray = core.imageCubeArray,
                shaderStorageImageExtendedFormats = core.shaderStorageImageExtendedFormats,
                shaderStorageImageReadWithoutFormat = core.shaderStorageImageReadWithoutFormat,
                shaderStorageImageWriteWithoutFormat = core.shaderStorageImageWriteWithoutFormat,
                shaderImageGatherExtended = core.shaderImageGatherExtended,
                shaderSampledImageArrayDynamicIndexing = core.shaderSampledImageArrayDynamicIndexing,
                shaderStorageBufferArrayDynamicIndexing = core.shaderStorageBufferArrayDynamicIndexing,
                depthClamp = core.depthClamp,
                fillModeNonSolid = core.fillModeNonSolid,
                pipelineStatisticsQuery = core.pipelineStatisticsQuery,
                fullDrawIndexUint32 = core.fullDrawIndexUint32,
            },
        };

        var enabledExtensions = new List<string>();
        if (!core13)
        {
            enabledExtensions.Add("VK_KHR_dynamic_rendering");
            enabledExtensions.Add("VK_KHR_synchronization2");
        }
        if (surface.IsNotNull || Has("VK_KHR_swapchain")) enabledExtensions.Add("VK_KHR_swapchain");
        if (Has("VK_KHR_portability_subset")) enabledExtensions.Add("VK_KHR_portability_subset");
        if (!core13 && features.PipelineCreationFeedback) enabledExtensions.Add("VK_EXT_pipeline_creation_feedback");
        if (features.AccelerationStructures)
        {
            enabledExtensions.Add("VK_KHR_acceleration_structure");
            enabledExtensions.Add("VK_KHR_deferred_host_operations");
            enableAs.pNext = enable.pNext;
            enable.pNext = &enableAs;
        }
        if (features.RayQuery)
        {
            enabledExtensions.Add("VK_KHR_ray_query");
            enableRq.pNext = enable.pNext;
            enable.pNext = &enableRq;
        }
        if (features.RayTracingPipeline)
        {
            enabledExtensions.Add("VK_KHR_ray_tracing_pipeline");
            enableRt.pNext = enable.pNext;
            enable.pNext = &enableRt;
        }
        if (features.MeshShaders)
        {
            enabledExtensions.Add("VK_EXT_mesh_shader");
            enableMesh.pNext = enable.pNext;
            enable.pNext = &enableMesh;
        }

        var priority = 1f;
        var queues = stackalloc VkDeviceQueueCreateInfo[2];
        queues[0] = new VkDeviceQueueCreateInfo { queueFamilyIndex = graphicsFamily, queueCount = 1, pQueuePriorities = &priority };
        queues[1] = new VkDeviceQueueCreateInfo { queueFamilyIndex = computeFamily, queueCount = 1, pQueuePriorities = &priority };
        using var extensionNames = new NativeStrings(enabledExtensions);
        var info = new VkDeviceCreateInfo
        {
            pNext = &enable,
            queueCreateInfoCount = features.AsyncCompute ? 2u : 1u,
            pQueueCreateInfos = queues,
            enabledExtensionCount = extensionNames.Count,
            ppEnabledExtensionNames = extensionNames.Pointers,
        };
        var result = api.vkCreateDevice(physical, &info, null, out VkDevice device);
        if (result != VkResult.Success) throw new InvalidOperationException($"vkCreateDevice failed: {result}.");
        var deviceApi = GetApi(instance, device);

        var allocatorInfo = new VmaAllocatorCreateInfo
        {
            flags = features.BufferDeviceAddress ? VmaAllocatorCreateFlags.BufferDeviceAddress : VmaAllocatorCreateFlags.None,
            physicalDevice = physical,
            device = device,
            instance = instance,
            vulkanApiVersion = core13 ? VkVersion.Version_1_3 : VkVersion.Version_1_2,
        };
        if (Vma.vmaCreateAllocator(in allocatorInfo, out var allocator) != VkResult.Success)
        {
            deviceApi.vkDestroyDevice();
            throw new InvalidOperationException("vmaCreateAllocator failed.");
        }

        var depthStencil = SupportsDepthAttachment(api, physical, VkFormat.D24UnormS8Uint) ? VkFormat.D24UnormS8Uint : VkFormat.D32SfloatS8Uint;
        return new VulkanDevice(instance, api, messenger, validationHandle, validation, options.Validation, surface,
            physical, device, deviceApi, allocator, graphicsFamily, computeFamily, features, properties.limits,
            NativeStrings.Read(properties.deviceName), properties.deviceType, properties.limits.timestampPeriod, depthStencil, core13)
        {
            GraphicsTimestampBits = families[graphicsFamily].timestampValidBits,
            Driver = driver,
        };
    }

    private static bool SupportsDepthAttachment(VkInstanceApi api, VkPhysicalDevice device, VkFormat format)
    {
        api.vkGetPhysicalDeviceFormatProperties(device, format, out var properties);
        return (properties.optimalTilingFeatures & VkFormatFeatureFlags.DepthStencilAttachment) != 0;
    }

    /// <summary>Whether a format supports every feature in <paramref name="required"/> with optimal tiling.</summary>
    public bool Supports(VkFormat format, VkFormatFeatureFlags required)
    {
        InstanceApi.vkGetPhysicalDeviceFormatProperties(PhysicalDevice, format, out var properties);
        return (properties.optimalTilingFeatures & required) == required;
    }

    private static VkQueueFamilyProperties[] QueueFamilies(VkInstanceApi api, VkPhysicalDevice device) =>
        VulkanEnumeration.Read<VkQueueFamilyProperties>((count, items) =>
        {
            api.vkGetPhysicalDeviceQueueFamilyProperties(device, count, items);
            return VkResult.Success;
        });

    private static HashSet<string> InstanceExtensions() =>
        ExtensionNames(VulkanEnumeration.Read<VkExtensionProperties>((count, items) => vkEnumerateInstanceExtensionProperties(count, items)));

    private static HashSet<string> InstanceLayers()
    {
        var properties = VulkanEnumeration.Read<VkLayerProperties>((count, items) => vkEnumerateInstanceLayerProperties(count, items));
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < properties.Length; i++)
        {
            fixed (byte* name = properties[i].layerName) names.Add(NativeStrings.Read(name));
        }
        return names;
    }

    private static HashSet<string> DeviceExtensions(VkInstanceApi api, VkPhysicalDevice device) =>
        ExtensionNames(VulkanEnumeration.Read<VkExtensionProperties>((count, items) =>
            api.vkEnumerateDeviceExtensionProperties(device, null, count, items)));

    private static HashSet<string> ExtensionNames(VkExtensionProperties[] properties)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < properties.Length; i++)
        {
            fixed (byte* name = properties[i].extensionName) names.Add(NativeStrings.Read(name));
        }
        return names;
    }

    /// <summary>Names a Vulkan object for debuggers and the validation layer's messages; nothing without debug utils.</summary>
    public void SetName(VkObjectType type, ulong handle, string? name)
    {
        if (!Features.DebugLabels || string.IsNullOrEmpty(name) || handle == 0) return;
        var text = NativeStrings.Allocate(name);
        try
        {
            var info = new VkDebugUtilsObjectNameInfoEXT { objectType = type, objectHandle = handle, pObjectName = text };
            InstanceApi.vkSetDebugUtilsObjectNameEXT(Device, &info);
        }
        finally
        {
            NativeMemory.Free(text);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Api.vkDeviceWaitIdle();
        Vma.vmaDestroyAllocator(Allocator);
        Api.vkDestroyDevice();
        if (Surface.IsNotNull) InstanceApi.vkDestroySurfaceKHR(Surface);
        if (_messenger.IsNotNull) InstanceApi.vkDestroyDebugUtilsMessengerEXT(_messenger);
        InstanceApi.vkDestroyInstance();
        if (_validationHandle.IsAllocated) _validationHandle.Free();
    }
}
