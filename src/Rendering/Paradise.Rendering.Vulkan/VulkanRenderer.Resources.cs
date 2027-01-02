using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Paradise.Rendering.Vulkan.Internal;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace Paradise.Rendering.Vulkan;

public sealed unsafe partial class VulkanRenderer
{
    public BufferHandle CreateBuffer(in BufferDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var features = _device.Features;
        var size = Math.Max(4, (desc.Size + 3) & ~3UL);
        var info = new VkBufferCreateInfo
        {
            size = size,
            usage = VulkanFormats.ToVk(desc.Usage, features.BufferDeviceAddress, features.AccelerationStructures),
            sharingMode = VkSharingMode.Exclusive,
        };
        var shared = ShareWithCompute(ref info.sharingMode, ref info.queueFamilyIndexCount, ref info.pQueueFamilyIndices);
        var allocation = new VmaAllocationCreateInfo { usage = VmaMemoryUsage.AutoPreferDevice };
        Vma.vmaCreateBuffer(_device.Allocator, in info, in allocation, out var buffer, out var memory).CheckResult();
        var resource = new BufferResource
        {
            Buffer = buffer,
            Allocation = memory,
            Size = size,
            Usage = desc.Usage,
            Shared = shared,
        };
        if ((info.usage & VkBufferUsageFlags.ShaderDeviceAddress) != 0)
        {
            var address = new VkBufferDeviceAddressInfo { buffer = buffer };
            resource.DeviceAddress = _device.Api.vkGetBufferDeviceAddress(&address);
        }
        _device.SetName(VkObjectType.Buffer, buffer.Handle, desc.Name);
        var (index, generation) = _buffers.Add(resource);
        return new BufferHandle(index, generation);
    }

    public BufferHandle CreateBufferWithData<T>(in BufferDesc desc, ReadOnlySpan<T> data) where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var byteSize = (ulong)data.Length * (ulong)Unsafe.SizeOf<T>();
        var handle = CreateBuffer(new BufferDesc(desc.Name, Math.Max(byteSize, desc.Size), desc.Usage | BufferUsage.CopyDst));
        UpdateBuffer(handle, 0, data);
        return handle;
    }

    public void UpdateBuffer<T>(BufferHandle handle, ulong offset, ReadOnlySpan<T> data) where T : unmanaged
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var bytes = MemoryMarshal.AsBytes(data);
        if (bytes.Length == 0) return;
        var buffer = ResolveBuffer(handle);
        if (offset + (ulong)bytes.Length > buffer.Size)
            throw new ArgumentOutOfRangeException(nameof(data), $"Writing {bytes.Length} bytes at {offset} overruns the {buffer.Size}-byte buffer.");

        var commands = BeginUploads();
        var (chunk, staging) = _staging.Allocate((ulong)bytes.Length, 4, _graphics);
        bytes.CopyTo(new Span<byte>(chunk.Mapped + staging, bytes.Length));
        Vma.vmaFlushAllocation(_device.Allocator, chunk.Allocation, staging, (ulong)bytes.Length);

        var end = offset + (ulong)bytes.Length;
        if (buffer.UploadEpoch == _copyGeneration && offset < buffer.UploadEnd && end > buffer.UploadStart)
        {
            UploadBarrier(commands);
            buffer.UploadEpoch = _copyGeneration;
            buffer.UploadStart = offset;
            buffer.UploadEnd = end;
        }
        else if (buffer.UploadEpoch == _copyGeneration)
        {
            buffer.UploadStart = Math.Min(buffer.UploadStart, offset);
            buffer.UploadEnd = Math.Max(buffer.UploadEnd, end);
        }
        else
        {
            buffer.UploadEpoch = _copyGeneration;
            buffer.UploadStart = offset;
            buffer.UploadEnd = end;
        }

        var copy = new VkBufferCopy { srcOffset = staging, dstOffset = offset, size = (ulong)bytes.Length };
        _device.Api.vkCmdCopyBuffer(commands, chunk.Buffer, buffer.Buffer, 1, &copy);
        buffer.State.WriteStages = VkPipelineStageFlags2.Copy;
        buffer.State.WriteAccess = VkAccessFlags2.TransferWrite;
        buffer.State.ReadStages = VkPipelineStageFlags2.None;
        buffer.State.VisibleStages = VkPipelineStageFlags2.None;
        buffer.LastBatch = _uploadBatch;
    }

    /// <summary>Opens the batch of uploads that runs before the next submission's stream.</summary>
    /// <remarks>Its first barrier orders every earlier submission's reads and writes before the copies, so each
    /// upload needs a barrier only against an earlier copy in the same batch.</remarks>
    private VkCommandBuffer BeginUploads()
    {
        if (_uploadsOpen) return _uploads;
        Collect();
        _uploads = _graphicsCommands.Begin(_graphics);
        _uploadsOpen = true;
        _uploadBatch++;
        _copyGeneration++;
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AllCommands,
            srcAccessMask = VkAccessFlags2.MemoryWrite,
            dstStageMask = VkPipelineStageFlags2.Copy,
            dstAccessMask = VkAccessFlags2.TransferWrite | VkAccessFlags2.TransferRead,
        };
        if (_device.Features.AccelerationStructures)
        {
            barrier.dstStageMask |= VkPipelineStageFlags2.AccelerationStructureBuildKHR;
            barrier.dstAccessMask |= VkAccessFlags2.AccelerationStructureWriteKHR | VkAccessFlags2.AccelerationStructureReadKHR | VkAccessFlags2.ShaderRead;
        }
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _device.CmdPipelineBarrier2(_uploads, &dependency);
        return _uploads;
    }

    private void UploadBarrier(VkCommandBuffer commands)
    {
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.Copy,
            srcAccessMask = VkAccessFlags2.TransferWrite,
            dstStageMask = VkPipelineStageFlags2.Copy,
            dstAccessMask = VkAccessFlags2.TransferWrite,
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        _device.CmdPipelineBarrier2(commands, &dependency);
        _copyGeneration++;
    }

    /// <summary>Submits the open upload batch on its own.</summary>
    private void FlushUploads()
    {
        if (!_uploadsOpen) return;
        _device.Api.vkEndCommandBuffer(_uploads).CheckResult();
        var commands = _uploads;
        _uploadsOpen = false;
        SubmitGraphics(new ReadOnlySpan<VkCommandBuffer>(&commands, 1), default, default);
    }

    public void DestroyBuffer(BufferHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_buffers.Detach(handle.Index, handle.Generation, out var buffer)) return;
        buffer.Released = true;
        ReleaseBuffer(buffer, RetireValue(buffer.LastBatch));
        Collect();
    }

    private void ReleaseBuffer(BufferResource buffer, ulong value) =>
        _retirement.Add(new Retirement.Entry(value, Retirement.Kind.Buffer, buffer.Buffer.Handle, buffer.Allocation));

    internal BufferResource ResolveBuffer(BufferHandle h)
    {
        if (!_buffers.TryGet(h.Index, h.Generation, out var buffer))
            throw new StaleHandleException($"Buffer handle ({h.Index},{h.Generation}) is stale or invalid.");
        return buffer;
    }

    // -------- Textures --------

    public TextureHandle CreateTexture(in TextureDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var required = TextureFormats.RequiredCompression(desc.Format);
        if ((SupportedTextureCompression & required) != required)
            throw new NotSupportedException(
                $"Texture format '{desc.Format}' requires {required} texture compression, which this device did not grant. " +
                "Check SupportedTextureCompression and upload a supported format instead.");

        if (desc.SampleCount > 1)
            throw new NotSupportedException(
                $"This backend's textures have one sample per pixel (asked for {desc.SampleCount}); check IRenderer.SupportsMultisampling.");

        var depth = VulkanFormats.IsDepth(desc.Format);
        var format = VulkanFormats.ToVk(desc.Format, _device.DepthStencilFormat);
        var is3D = desc.Dimension == TextureDimension.D3;
        var layers = is3D ? 1 : Math.Max(1, desc.DepthOrArrayLayers);
        var mips = Math.Max(1, desc.MipLevelCount);
        var info = new VkImageCreateInfo
        {
            imageType = desc.Dimension switch
            {
                TextureDimension.D1 => VkImageType.Image1D,
                TextureDimension.D3 => VkImageType.Image3D,
                _ => VkImageType.Image2D,
            },
            format = format,
            extent = new VkExtent3D { width = Math.Max(1, desc.Width), height = Math.Max(1, desc.Height), depth = is3D ? Math.Max(1, desc.DepthOrArrayLayers) : 1 },
            mipLevels = mips,
            arrayLayers = layers,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VulkanFormats.ToVk(desc.Usage, depth) | VkImageUsageFlags.TransferDst | VkImageUsageFlags.TransferSrc,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
            flags = layers >= 6 && desc.Width == desc.Height ? VkImageCreateFlags.CubeCompatible : VkImageCreateFlags.None,
        };
        // Attachments stay exclusive: concurrent sharing can cost them their compression, and a pass that binds one
        // runs in order instead.
        var shared = (desc.Usage & TextureUsage.RenderAttachment) == 0
            && ShareWithCompute(ref info.sharingMode, ref info.queueFamilyIndexCount, ref info.pQueueFamilyIndices);
        var allocation = new VmaAllocationCreateInfo { usage = VmaMemoryUsage.AutoPreferDevice };
        Vma.vmaCreateImage(_device.Allocator, in info, in allocation, out var image, out var memory).CheckResult();
        var texture = new TextureResource
        {
            Image = image,
            Allocation = memory,
            Format = format,
            EngineFormat = desc.Format,
            Aspect = VulkanFormats.AspectOf(desc.Format),
            Dimension = desc.Dimension,
            Width = info.extent.width,
            Height = info.extent.height,
            Depth = info.extent.depth,
            MipLevels = mips,
            ArrayLayers = layers,
            Usage = desc.Usage,
            Shared = shared,
        };
        texture.ResetStates(VkImageLayout.Undefined);
        var viewType = desc.Dimension switch
        {
            TextureDimension.D3 => VkImageViewType.Image3D,
            TextureDimension.D1 => VkImageViewType.Image1D,
            _ => layers > 1 ? VkImageViewType.Image2DArray : VkImageViewType.Image2D,
        };
        texture.Default = CreateView(texture, viewType, 0, mips, 0, layers, owns: true);
        texture.DefaultView = texture.Default.View;
        _device.SetName(VkObjectType.Image, image.Handle, desc.Name);
        var (index, generation) = _textures.Add(texture);
        return new TextureHandle(index, generation);
    }

    private ViewResource CreateView(TextureResource texture, VkImageViewType type, uint baseMip, uint mips, uint baseLayer, uint layers, bool owns)
    {
        // A sampled or attached depth view names the depth aspect alone; barriers still cover every aspect.
        var aspect = (texture.Aspect & VkImageAspectFlags.Depth) != 0 ? VkImageAspectFlags.Depth : texture.Aspect;
        var info = new VkImageViewCreateInfo
        {
            image = texture.Image,
            viewType = type,
            format = texture.Format,
            subresourceRange = new VkImageSubresourceRange
            {
                aspectMask = aspect,
                baseMipLevel = baseMip,
                levelCount = mips,
                baseArrayLayer = baseLayer,
                layerCount = layers,
            },
        };
        VkImageView view;
        _device.Api.vkCreateImageView(&info, &view).CheckResult();
        return new ViewResource
        {
            View = view,
            Texture = texture,
            BaseMip = baseMip,
            MipCount = mips,
            BaseLayer = baseLayer,
            LayerCount = layers,
            Aspect = aspect,
            OwnsView = owns,
        };
    }

    public void WriteTexture(TextureHandle handle, uint mipLevel, ReadOnlySpan<byte> data, uint bytesPerRow, uint rowsPerImage, uint width, uint height, uint depthOrArrayLayers = 1)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var texture = ResolveTexture(handle);
        var layers = texture.Dimension == TextureDimension.D3 ? 1 : Math.Max(1, depthOrArrayLayers);
        var depth = texture.Dimension == TextureDimension.D3 ? Math.Max(1, depthOrArrayLayers) : 1;
        CopyToTexture(texture, mipLevel, 0, 0, 0, layers, data, bytesPerRow, rowsPerImage, width, height, depth);
    }

    public void WriteTextureRegion(TextureHandle handle, uint mipLevel, uint originX, uint originY, ReadOnlySpan<byte> data, uint bytesPerRow, uint width, uint height)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var texture = ResolveTexture(handle);
        CopyToTexture(texture, mipLevel, originX, originY, 0, 1, data, bytesPerRow, height, width, height, 1);
    }

    private void CopyToTexture(TextureResource texture, uint mip, uint x, uint y, uint baseLayer, uint layers, ReadOnlySpan<byte> data,
        uint bytesPerRow, uint rowsPerImage, uint width, uint height, uint depth)
    {
        if (data.Length == 0) return;
        var (blockBytes, block) = VulkanFormats.TexelBlock(texture.EngineFormat);
        var commands = BeginUploads();
        var (chunk, staging) = _staging.Allocate((ulong)data.Length, blockBytes, _graphics);
        data.CopyTo(new Span<byte>(chunk.Mapped + staging, data.Length));
        Vma.vmaFlushAllocation(_device.Allocator, chunk.Allocation, staging, (ulong)data.Length);

        TransitionForUpload(commands, texture, mip, baseLayer, layers);

        var mipWidth = Math.Max(1, texture.Width >> (int)mip);
        var mipHeight = Math.Max(1, texture.Height >> (int)mip);
        var copy = new VkBufferImageCopy
        {
            bufferOffset = staging,
            bufferRowLength = bytesPerRow / blockBytes * block,
            bufferImageHeight = Math.Max(rowsPerImage, 1) * block,
            imageSubresource = new VkImageSubresourceLayers
            {
                aspectMask = texture.Aspect & ~VkImageAspectFlags.Stencil,
                mipLevel = mip,
                baseArrayLayer = baseLayer,
                layerCount = layers,
            },
            imageOffset = new VkOffset3D { x = (int)x, y = (int)y, z = 0 },
            imageExtent = new VkExtent3D
            {
                width = Math.Min(width, mipWidth - x),
                height = Math.Min(height, mipHeight - y),
                depth = Math.Min(depth, Math.Max(1, texture.Depth >> (int)mip)),
            },
        };
        _device.Api.vkCmdCopyBufferToImage(commands, chunk.Buffer, texture.Image, VkImageLayout.TransferDstOptimal, 1, &copy);
        texture.LastBatch = _uploadBatch;
    }

    private void TransitionForUpload(VkCommandBuffer commands, TextureResource texture, uint mip, uint baseLayer, uint layers)
    {
        for (var layer = baseLayer; layer < baseLayer + layers; layer++)
        {
            ref var state = ref texture.StateOf(mip, layer);
            var copiedThisBatch = state.WriteStages == VkPipelineStageFlags2.Copy && state.Layout == VkImageLayout.TransferDstOptimal
                && state.Epoch == _copyGeneration;
            var barrier = new VkImageMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.Copy,
                srcAccessMask = copiedThisBatch ? VkAccessFlags2.TransferWrite : VkAccessFlags2.None,
                dstStageMask = VkPipelineStageFlags2.Copy,
                dstAccessMask = VkAccessFlags2.TransferWrite,
                oldLayout = state.Layout == VkImageLayout.TransferDstOptimal ? VkImageLayout.TransferDstOptimal : state.Layout,
                newLayout = VkImageLayout.TransferDstOptimal,
                srcQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                dstQueueFamilyIndex = VK_QUEUE_FAMILY_IGNORED,
                image = texture.Image,
                subresourceRange = new VkImageSubresourceRange
                {
                    aspectMask = texture.Aspect,
                    baseMipLevel = mip,
                    levelCount = 1,
                    baseArrayLayer = layer,
                    layerCount = 1,
                },
            };
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
            _device.CmdPipelineBarrier2(commands, &dependency);
            state.Layout = VkImageLayout.TransferDstOptimal;
            state.WriteStages = VkPipelineStageFlags2.Copy;
            state.WriteAccess = VkAccessFlags2.TransferWrite;
            state.ReadStages = VkPipelineStageFlags2.None;
            state.VisibleStages = VkPipelineStageFlags2.None;
            state.Epoch = _copyGeneration;
        }
    }

    public void DestroyTexture(TextureHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_textures.Detach(handle.Index, handle.Generation, out var texture)) return;
        texture.Released = true;
        ReleaseTexture(texture, RetireValue(texture.LastBatch));
        Collect();
    }

    private void ReleaseTexture(TextureResource texture, ulong value)
    {
        _retirement.Add(new Retirement.Entry(value, Retirement.Kind.ImageView, texture.DefaultView.Handle));
        if (texture.OwnsImage) _retirement.Add(new Retirement.Entry(value, Retirement.Kind.Image, texture.Image.Handle, texture.Allocation));
    }

    internal TextureResource ResolveTexture(TextureHandle h)
    {
        if (!_textures.TryGet(h.Index, h.Generation, out var texture))
            throw new StaleHandleException($"Texture handle ({h.Index},{h.Generation}) is stale or invalid.");
        return texture;
    }

    public TextureViewHandle CreateTextureView(in TextureViewDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var texture = ResolveTexture(desc.Texture);
        var type = desc.Dimension switch
        {
            TextureViewDimension.D2 => VkImageViewType.Image2D,
            TextureViewDimension.D2Array => VkImageViewType.Image2DArray,
            TextureViewDimension.Cube => VkImageViewType.ImageCube,
            TextureViewDimension.D3 => VkImageViewType.Image3D,
            _ => throw new NotSupportedException($"View dimension '{desc.Dimension}' has no Vulkan mapping."),
        };
        var layers = desc.Dimension == TextureViewDimension.D3 ? 1 : Math.Max(1, desc.ArrayLayerCount);
        var baseLayer = desc.Dimension == TextureViewDimension.D3 ? 0 : desc.BaseArrayLayer;
        var view = CreateView(texture, type, desc.BaseMipLevel, Math.Max(1, desc.MipLevelCount), baseLayer, layers, owns: true);
        _device.SetName(VkObjectType.ImageView, view.View.Handle, desc.Name);
        var (index, generation) = _views.Add(view);
        return new TextureViewHandle(index, generation);
    }

    public void DestroyTextureView(TextureViewHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_views.Detach(handle.Index, handle.Generation, out var view)) return;
        ReleaseView(view, _graphics.Submitted);
        Collect();
    }

    private void ReleaseView(ViewResource view, ulong value)
    {
        if (view.OwnsView) _retirement.Add(new Retirement.Entry(value, Retirement.Kind.ImageView, view.View.Handle));
    }

    internal ViewResource ResolveView(TextureViewHandle h)
    {
        if (!_views.TryGet(h.Index, h.Generation, out var view))
            throw new StaleHandleException($"Texture view handle ({h.Index},{h.Generation}) is stale or invalid.");
        return view;
    }

    // -------- Samplers --------

    public SamplerHandle CreateSampler(in SamplerDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var anisotropy = desc.MaxAnisotropy > 1 && _device.Features.SamplerAnisotropy;
        var info = new VkSamplerCreateInfo
        {
            magFilter = VulkanFormats.ToVk(desc.MagFilter),
            minFilter = VulkanFormats.ToVk(desc.MinFilter),
            mipmapMode = VulkanFormats.ToVkMipmap(desc.MipmapFilter),
            addressModeU = VulkanFormats.ToVk(desc.AddressU),
            addressModeV = VulkanFormats.ToVk(desc.AddressV),
            addressModeW = VulkanFormats.ToVk(desc.AddressW),
            anisotropyEnable = anisotropy,
            maxAnisotropy = anisotropy ? Math.Min(desc.MaxAnisotropy, _device.Limits.maxSamplerAnisotropy) : 1f,
            compareEnable = desc.Compare is not null,
            compareOp = desc.Compare is { } compare ? VulkanFormats.ToVk(compare) : VkCompareOp.Never,
            minLod = 0,
            maxLod = 32,
            borderColor = VkBorderColor.FloatTransparentBlack,
        };
        VkSampler sampler;
        _device.Api.vkCreateSampler(&info, &sampler).CheckResult();
        _device.SetName(VkObjectType.Sampler, sampler.Handle, desc.Name);
        var (index, generation) = _samplers.Add(new SamplerResource { Sampler = sampler });
        return new SamplerHandle(index, generation);
    }

    public void DestroySampler(SamplerHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_samplers.Detach(handle.Index, handle.Generation, out var sampler)) return;
        _retirement.Add(new Retirement.Entry(_graphics.Submitted, Retirement.Kind.Sampler, sampler.Sampler.Handle));
        Collect();
    }

    private SamplerResource ResolveSampler(SamplerHandle h)
    {
        if (!_samplers.TryGet(h.Index, h.Generation, out var sampler))
            throw new StaleHandleException($"Sampler handle ({h.Index},{h.Generation}) is stale or invalid.");
        return sampler;
    }

    // -------- Bind groups --------

    public BindGroupHandle CreateBindGroup(in BindGroupDesc desc)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var layoutLease = _descriptors.Acquire(desc.Layout);
        try
        {
            var layout = layoutLease.Value;
            var entries = desc.Entries.Span;
            var variableCount = 1u;
            foreach (var e in entries) variableCount = Math.Max(variableCount, e.ArrayElement + 1);
            var (set, pool) = _descriptors.Allocate(layout, layout.VariableCapacity > 0 ? Math.Min(variableCount, layout.VariableCapacity) : 0);
            var group = new BindGroupResource { Set = set, Pool = pool, Layout = layout.Layout, LayoutLease = layoutLease };
            try
            {
                WriteDescriptors(group, layout, entries);
            }
            catch
            {
                _device.Api.vkFreeDescriptorSets(pool.Pool, 1, &set);
                pool.Release();
                throw;
            }
            _device.SetName(VkObjectType.DescriptorSet, set.Handle, desc.Name);
            var (index, generation) = _bindGroups.Add(group);
            return new BindGroupHandle(index, generation);
        }
        catch
        {
            layoutLease.Dispose();
            throw;
        }
    }

    private void WriteDescriptors(BindGroupResource group, SetLayout layout, ReadOnlySpan<BindGroupEntryDesc> entries)
    {
        var writes = new VkWriteDescriptorSet[entries.Length];
        var images = new VkDescriptorImageInfo[entries.Length];
        var buffers = new VkDescriptorBufferInfo[entries.Length];
        var structures = new VkAccelerationStructureKHR[entries.Length];
        var structureWrites = new VkWriteDescriptorSetAccelerationStructureKHR[entries.Length];
        var uses = new BindingUse[entries.Length];
        var useCount = 0;
        fixed (VkDescriptorImageInfo* pImages = images)
        fixed (VkDescriptorBufferInfo* pBuffers = buffers)
        fixed (VkAccelerationStructureKHR* pStructures = structures)
        fixed (VkWriteDescriptorSetAccelerationStructureKHR* pStructureWrites = structureWrites)
        {
            for (var i = 0; i < entries.Length; i++)
            {
                ref readonly var e = ref entries[i];
                var slot = IndexOf(layout, e.Binding);
                var type = layout.Types[slot];
                var visibility = layout.Entries[slot].Visibility;
                var layoutEntry = layout.Entries[slot];
                writes[i] = new VkWriteDescriptorSet
                {
                    dstSet = group.Set,
                    dstBinding = e.Binding,
                    dstArrayElement = e.ArrayElement,
                    descriptorCount = 1,
                    descriptorType = type,
                };
                switch (e.Kind)
                {
                    case BindGroupEntryKind.Buffer:
                    {
                        var buffer = ResolveBuffer(e.Buffer);
                        var range = e.Size == 0 ? buffer.Size - e.Offset : e.Size;
                        pBuffers[i] = new VkDescriptorBufferInfo { buffer = buffer.Buffer, offset = e.Offset, range = range };
                        writes[i].pBufferInfo = &pBuffers[i];
                        var writesBuffer = layoutEntry.Type == BindingResourceType.StorageBuffer;
                        var access = type is VkDescriptorType.UniformBuffer or VkDescriptorType.UniformBufferDynamic
                            ? VkAccessFlags2.UniformRead
                            : writesBuffer ? VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite : VkAccessFlags2.ShaderStorageRead;
                        uses[useCount++] = new BindingUse(buffer, null, null, visibility, access, writesBuffer, default);
                        if (layoutEntry.HasDynamicOffset) group.HasDynamicOffset = true;
                        break;
                    }
                    case BindGroupEntryKind.Texture:
                    case BindGroupEntryKind.TextureView:
                    {
                        var view = e.Kind == BindGroupEntryKind.Texture ? ResolveTexture(e.Texture).Default! : ResolveView(e.View);
                        var storage = type == VkDescriptorType.StorageImage;
                        var imageLayout = storage ? VkImageLayout.General : VkImageLayout.ReadOnlyOptimal;
                        pImages[i] = new VkDescriptorImageInfo { imageView = view.View, imageLayout = imageLayout };
                        writes[i].pImageInfo = &pImages[i];
                        var writesImage = storage && layoutEntry.Access != StorageTextureAccess.ReadOnly;
                        var access = storage
                            ? VkAccessFlags2.ShaderStorageRead | (writesImage ? VkAccessFlags2.ShaderStorageWrite : VkAccessFlags2.None)
                            : VkAccessFlags2.ShaderSampledRead;
                        uses[useCount++] = new BindingUse(null, view, null, visibility, access, writesImage, imageLayout);
                        break;
                    }
                    case BindGroupEntryKind.Sampler:
                        pImages[i] = new VkDescriptorImageInfo { sampler = ResolveSampler(e.Sampler).Sampler };
                        writes[i].pImageInfo = &pImages[i];
                        break;
                    case BindGroupEntryKind.AccelerationStructure:
                    {
                        var structure = ResolveAccelerationStructure(e.AccelerationStructure);
                        pStructures[i] = structure.Structure;
                        pStructureWrites[i] = new VkWriteDescriptorSetAccelerationStructureKHR { accelerationStructureCount = 1, pAccelerationStructures = &pStructures[i] };
                        writes[i].pNext = &pStructureWrites[i];
                        uses[useCount++] = new BindingUse(null, null, structure, visibility, VkAccessFlags2.AccelerationStructureReadKHR, false, default);
                        break;
                    }
                    default:
                        throw new NotSupportedException($"Bind group entry kind '{e.Kind}' is not supported.");
                }
            }

            fixed (VkWriteDescriptorSet* pWrites = writes)
                _device.Api.vkUpdateDescriptorSets((uint)writes.Length, pWrites, 0, null);
        }
        group.Uses = uses.AsSpan(0, useCount).ToArray();
    }

    private static int IndexOf(SetLayout layout, uint binding)
    {
        for (var i = 0; i < layout.Entries.Length; i++)
            if (layout.Entries[i].Binding == binding) return i;
        throw new InvalidOperationException($"Binding {binding} is not in the bind group's layout.");
    }

    public void DestroyBindGroup(BindGroupHandle handle)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_bindGroups.Detach(handle.Index, handle.Generation, out var group)) return;
        ReleaseBindGroup(group, _graphics.Submitted);
        Collect();
    }

    private void ReleaseBindGroup(BindGroupResource group, ulong value)
    {
        _retirement.Add(new Retirement.Entry(value, Retirement.Kind.DescriptorSet, group.Set.Handle, default, group.Pool.Pool, group.Pool));
        group.LayoutLease?.Dispose();
        group.LayoutLease = null;
    }

    internal BindGroupResource ResolveBindGroup(BindGroupHandle h)
    {
        if (!_bindGroups.TryGet(h.Index, h.Generation, out var group))
            throw new StaleHandleException($"BindGroup handle ({h.Index},{h.Generation}) is stale or invalid.");
        return group;
    }
}
