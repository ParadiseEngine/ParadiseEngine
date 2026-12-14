using System;
using System.Buffers.Binary;
using System.IO;
using Paradise.Rendering.Internal;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>The file a device's <see cref="VkPipelineCache"/> is kept in between runs.</summary>
/// <remarks>Named by vendor, device and pipeline cache UUID, so each GPU keeps its own, and tagged with those and the
/// driver version as well: a driver update makes the old file a miss before its data reaches the driver, which
/// some drivers do not validate safely.</remarks>
internal sealed class PipelineCacheFile
{
    private readonly byte[] _tag;

    private PipelineCacheFile(string path, byte[] tag)
    {
        Path = path;
        _tag = tag;
    }

    public string Path { get; }

    public static unsafe PipelineCacheFile For(VulkanDevice device, string directory)
    {
        device.InstanceApi.vkGetPhysicalDeviceProperties(device.PhysicalDevice, out var properties);
        var uuid = new ReadOnlySpan<byte>(properties.pipelineCacheUUID, 16);
        var tag = new byte[12 + uuid.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(tag, properties.vendorID);
        BinaryPrimitives.WriteUInt32LittleEndian(tag.AsSpan(4), properties.deviceID);
        BinaryPrimitives.WriteUInt32LittleEndian(tag.AsSpan(8), properties.driverVersion);
        uuid.CopyTo(tag.AsSpan(12));
        var name = $"{properties.vendorID:x4}-{properties.deviceID:x4}-{Convert.ToHexString(uuid)}.bin";
        return new PipelineCacheFile(System.IO.Path.Combine(System.IO.Path.GetFullPath(directory), name), tag);
    }

    /// <summary>The cache data an earlier run saved for this device and driver, or null.</summary>
    public byte[]? Read() => PipelineCacheFiles.Read(Path, _tag);

    /// <summary>Replaces the file with <paramref name="data"/>; a failure leaves the old file and costs only compile time.</summary>
    public bool Write(ReadOnlySpan<byte> data) => PipelineCacheFiles.Write(Path, _tag, data);
}
