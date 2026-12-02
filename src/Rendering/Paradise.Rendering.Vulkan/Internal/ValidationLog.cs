using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Extensions.Logging;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>Receives the validation layer's and the loader's messages on whatever thread the driver reports from.</summary>
/// <remarks>Errors are queued for the render thread, which raises them as <see cref="VulkanValidationException"/>;
/// everything is also logged. The callback is static and finds this object through a GC handle passed as user
/// data, so no delegate is pinned for the device's lifetime.</remarks>
internal sealed unsafe partial class ValidationLog
{
    private readonly ILogger _logger;
    private readonly ConcurrentQueue<string> _errors = new();
    private int _errorCount;

    public ValidationLog(ILogger logger) => _logger = logger;

    public int ErrorCount => Volatile.Read(ref _errorCount);

    /// <summary>The errors reported since the last call, oldest first; empty when there were none.</summary>
    public IReadOnlyList<string> DrainErrors()
    {
        if (_errors.IsEmpty) return [];
        var drained = new List<string>();
        while (_errors.TryDequeue(out var message)) drained.Add(message);
        return drained;
    }

    [UnmanagedCallersOnly]
    public static uint Callback(VkDebugUtilsMessageSeverityFlagsEXT severity, VkDebugUtilsMessageTypeFlagsEXT types,
        VkDebugUtilsMessengerCallbackDataEXT* data, void* userData)
    {
        if (userData is null || data is null) return VK_FALSE;
        if (GCHandle.FromIntPtr((nint)userData).Target is not ValidationLog log) return VK_FALSE;
        var message = Marshal.PtrToStringUTF8((nint)data->pMessage) ?? string.Empty;
        log.Report(severity, types, data->messageIdNumber, message);
        return VK_FALSE;
    }

    private void Report(VkDebugUtilsMessageSeverityFlagsEXT severity, VkDebugUtilsMessageTypeFlagsEXT types, int id, string message)
    {
        if ((severity & VkDebugUtilsMessageSeverityFlagsEXT.Error) != 0)
        {
            LogError(_logger, types, id, message);
            if ((types & VkDebugUtilsMessageTypeFlagsEXT.Validation) != 0)
            {
                _errors.Enqueue(message);
                Interlocked.Increment(ref _errorCount);
            }
        }
        else if ((severity & VkDebugUtilsMessageSeverityFlagsEXT.Warning) != 0)
        {
            LogWarning(_logger, types, id, message);
        }
        else
        {
            LogInformation(_logger, types, id, message);
        }
    }

    [LoggerMessage(EventId = 71, Level = LogLevel.Error, Message = "Vulkan {Types} 0x{Id:x8}: {Text}")]
    private static partial void LogError(ILogger logger, VkDebugUtilsMessageTypeFlagsEXT types, int id, string text);

    [LoggerMessage(EventId = 72, Level = LogLevel.Warning, Message = "Vulkan {Types} 0x{Id:x8}: {Text}")]
    private static partial void LogWarning(ILogger logger, VkDebugUtilsMessageTypeFlagsEXT types, int id, string text);

    [LoggerMessage(EventId = 73, Level = LogLevel.Information, Message = "Vulkan {Types} 0x{Id:x8}: {Text}")]
    private static partial void LogInformation(ILogger logger, VkDebugUtilsMessageTypeFlagsEXT types, int id, string text);
}
