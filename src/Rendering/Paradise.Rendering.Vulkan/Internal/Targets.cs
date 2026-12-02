using System;
using Vortice.Vulkan;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>Where a presenting submission renders: a persistent offscreen image or a swapchain's current image.</summary>
internal interface IVulkanTarget : IDisposable
{
    TextureFormat ColorFormat { get; }
    uint Width { get; }
    uint Height { get; }

    /// <summary>Whether acquisition blocks once enough frames are queued; an offscreen target does not.</summary>
    bool PacesFrames { get; }

    /// <summary>Whether a frame can be copied out before presentation.</summary>
    bool SupportsCapture { get; }

    /// <summary>The image a caller may read after rendering, or null when frames do not outlive presentation.</summary>
    TextureResource? Readable { get; }

    /// <summary>The image acquired for this frame, between <see cref="TryAcquire"/> and <see cref="Present"/>.</summary>
    ViewResource? Current { get; }

    void Resize(uint width, uint height);

    /// <summary>Acquires the frame's image, or false to skip a frame whose swapchain went out of date.</summary>
    /// <param name="wait">A binary semaphore the submission must wait on before writing the image, or null.</param>
    bool TryAcquire(out ViewResource view, out VkSemaphore wait);

    /// <summary>The binary semaphore the submission signals for <see cref="Present"/>, or null when nothing waits.</summary>
    VkSemaphore PresentSignal { get; }

    /// <summary>Hands the acquired image to the display after the submission that rendered it.</summary>
    void Present();

    /// <summary>Gives up on an acquired image that could not be handed back: the next acquisition starts afresh.</summary>
    void Abandon();
}

/// <summary>A persistent B8G8R8A8 image: the target of a headless renderer, readable after every frame.</summary>
internal sealed unsafe class OffscreenTarget : IVulkanTarget
{
    private readonly VulkanDevice _device;
    private readonly Retirement _retirement;
    private readonly Timeline _timeline;
    private TextureResource _texture;

    public OffscreenTarget(VulkanDevice device, Retirement retirement, Timeline timeline, uint width, uint height)
    {
        _device = device;
        _retirement = retirement;
        _timeline = timeline;
        _texture = Create(Math.Max(1, width), Math.Max(1, height));
    }

    public TextureFormat ColorFormat => TextureFormat.Bgra8Unorm;
    public uint Width => _texture.Width;
    public uint Height => _texture.Height;
    public bool PacesFrames => false;
    public bool SupportsCapture => true;
    public TextureResource? Readable => _texture;
    public ViewResource? Current => _texture.Default;
    public VkSemaphore PresentSignal => default;

    public void Resize(uint width, uint height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (width == _texture.Width && height == _texture.Height) return;
        Retire(_texture);
        _texture = Create(width, height);
    }

    public bool TryAcquire(out ViewResource view, out VkSemaphore wait)
    {
        view = _texture.Default!;
        wait = default;
        return true;
    }

    public void Present()
    {
    }

    public void Abandon()
    {
    }

    private TextureResource Create(uint width, uint height)
    {
        var info = new VkImageCreateInfo
        {
            imageType = VkImageType.Image2D,
            format = VkFormat.B8G8R8A8Unorm,
            extent = new VkExtent3D { width = width, height = height, depth = 1 },
            mipLevels = 1,
            arrayLayers = 1,
            samples = VkSampleCountFlags.Count1,
            tiling = VkImageTiling.Optimal,
            usage = VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst | VkImageUsageFlags.Sampled,
            sharingMode = VkSharingMode.Exclusive,
            initialLayout = VkImageLayout.Undefined,
        };
        var allocation = new VmaAllocationCreateInfo { usage = VmaMemoryUsage.AutoPreferDevice };
        Vma.vmaCreateImage(_device.Allocator, in info, in allocation, out var image, out var memory).CheckResult();
        var texture = new TextureResource
        {
            Image = image,
            Allocation = memory,
            Format = VkFormat.B8G8R8A8Unorm,
            EngineFormat = TextureFormat.Bgra8Unorm,
            Aspect = VkImageAspectFlags.Color,
            Dimension = TextureDimension.D2,
            Width = width,
            Height = height,
            Depth = 1,
            MipLevels = 1,
            ArrayLayers = 1,
            Usage = TextureUsage.RenderAttachment | TextureUsage.CopySrc | TextureUsage.CopyDst | TextureUsage.TextureBinding,
        };
        texture.ResetStates(VkImageLayout.Undefined);
        texture.DefaultView = CreateView(_device, image, VkFormat.B8G8R8A8Unorm);
        texture.Default = new ViewResource
        {
            View = texture.DefaultView,
            Texture = texture,
            MipCount = 1,
            LayerCount = 1,
            Aspect = VkImageAspectFlags.Color,
            OwnsView = true,
        };
        _device.SetName(VkObjectType.Image, image.Handle, "ParadiseOffscreenTarget");
        return texture;
    }

    internal static VkImageView CreateView(VulkanDevice device, VkImage image, VkFormat format)
    {
        var info = new VkImageViewCreateInfo
        {
            image = image,
            viewType = VkImageViewType.Image2D,
            format = format,
            subresourceRange = new VkImageSubresourceRange { aspectMask = VkImageAspectFlags.Color, levelCount = 1, layerCount = 1 },
        };
        VkImageView view;
        device.Api.vkCreateImageView(&info, &view).CheckResult();
        return view;
    }

    private void Retire(TextureResource texture)
    {
        _retirement.Add(new Retirement.Entry(_timeline.Submitted, Retirement.Kind.ImageView, texture.DefaultView.Handle));
        _retirement.Add(new Retirement.Entry(_timeline.Submitted, Retirement.Kind.Image, texture.Image.Handle, texture.Allocation));
    }

    public void Dispose() => Retire(_texture);
}

/// <summary>A window's swapchain: acquires an image per frame, presents it, and rebuilds when it goes out of date.</summary>
internal sealed unsafe class SwapchainTarget : IVulkanTarget
{
    private readonly VulkanDevice _device;
    private readonly bool _allowCapture;
    private readonly VulkanPresentMode _presentMode;
    private VkSwapchainKHR _swapchain;
    private TextureResource[] _images = [];
    private VkSemaphore[] _renderFinished = [];
    private readonly VkSemaphore[] _acquired;
    private int _acquireSlot;
    private uint _imageIndex;
    private bool _acquiredImage;
    private bool _outdated;
    private bool _abandoned;
    private VkFormat _format;

    public SwapchainTarget(VulkanDevice device, uint width, uint height, bool allowCapture, VulkanPresentMode presentMode, int framesInFlight)
    {
        _device = device;
        _allowCapture = allowCapture;
        _presentMode = presentMode;
        Width = Math.Max(1, width);
        Height = Math.Max(1, height);
        _acquired = new VkSemaphore[Math.Max(2, framesInFlight + 1)];
        for (var i = 0; i < _acquired.Length; i++) _acquired[i] = CreateSemaphore();
        Build();
    }

    public TextureFormat ColorFormat => VulkanFormats.FromVk(_format);
    public uint Width { get; private set; }
    public uint Height { get; private set; }
    public bool PacesFrames => true;
    public bool SupportsCapture { get; private set; }
    public TextureResource? Readable => null;
    public ViewResource? Current => _acquiredImage ? _images[_imageIndex].Default : null;
    public VkSemaphore PresentSignal => _acquiredImage ? _renderFinished[_imageIndex] : default;

    public void Resize(uint width, uint height)
    {
        width = Math.Max(1, width);
        height = Math.Max(1, height);
        if (width == Width && height == Height) return;
        Width = width;
        Height = height;
        _outdated = true;
    }

    public bool TryAcquire(out ViewResource view, out VkSemaphore wait)
    {
        if (_outdated) Build();
        if (_abandoned) RecreateAcquireSemaphores();
        var semaphore = _acquired[_acquireSlot];
        uint index;
        var result = _device.Api.vkAcquireNextImageKHR(_swapchain, ulong.MaxValue, semaphore, default, &index);
        if (result == VkResult.ErrorOutOfDateKHR)
        {
            Build();
            view = null!;
            wait = default;
            return false;
        }
        if (result != VkResult.Success && result != VkResult.SuboptimalKHR) result.CheckResult();
        if (result == VkResult.SuboptimalKHR) _outdated = true;
        _acquireSlot = (_acquireSlot + 1) % _acquired.Length;
        _imageIndex = index;
        _acquiredImage = true;
        var texture = _images[index];
        // The previous contents are gone once presented; nothing loads them.
        texture.States[0].Layout = VkImageLayout.Undefined;
        view = texture.Default!;
        wait = semaphore;
        return true;
    }

    public void Present()
    {
        if (!_acquiredImage) return;
        _acquiredImage = false;
        var swapchain = _swapchain;
        var index = _imageIndex;
        var signal = _renderFinished[index];
        var info = new VkPresentInfoKHR
        {
            waitSemaphoreCount = 1,
            pWaitSemaphores = &signal,
            swapchainCount = 1,
            pSwapchains = &swapchain,
            pImageIndices = &index,
        };
        var result = _device.Api.vkQueuePresentKHR(_device.GraphicsQueue, &info);
        if (result != VkResult.Success) _outdated = true;
        if (result is not (VkResult.ErrorOutOfDateKHR or VkResult.SuboptimalKHR)) result.CheckResult();
    }

    /// <summary>The image stays acquired and its acquire semaphore may stay signaled, so the swapchain is rebuilt, which
    /// releases its images, and the acquire semaphores are replaced before the next acquisition.</summary>
    public void Abandon()
    {
        _acquiredImage = false;
        _outdated = true;
        _abandoned = true;
    }

    /// <summary>Replaces every acquire semaphore; runs after <see cref="Build"/> has waited for the device and destroyed
    /// the swapchain whose acquisitions could still signal them.</summary>
    private void RecreateAcquireSemaphores()
    {
        for (var i = 0; i < _acquired.Length; i++)
        {
            _device.Api.vkDestroySemaphore(_acquired[i]);
            _acquired[i] = CreateSemaphore();
        }
        _acquireSlot = 0;
        _abandoned = false;
    }

    private void Build()
    {
        _device.Api.vkDeviceWaitIdle().CheckResult();
        var api = _device.InstanceApi;
        api.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(_device.PhysicalDevice, _device.Surface, out var caps).CheckResult();

        uint formatCount = 0;
        api.vkGetPhysicalDeviceSurfaceFormatsKHR(_device.PhysicalDevice, _device.Surface, &formatCount, null).CheckResult();
        var formats = stackalloc VkSurfaceFormatKHR[(int)formatCount];
        api.vkGetPhysicalDeviceSurfaceFormatsKHR(_device.PhysicalDevice, _device.Surface, &formatCount, formats).CheckResult();
        var chosen = formats[0];
        for (var i = 0; i < formatCount; i++)
        {
            if (formats[i].format is VkFormat.B8G8R8A8Unorm or VkFormat.R8G8B8A8Unorm && formats[i].colorSpace == VkColorSpaceKHR.SrgbNonLinear)
            {
                chosen = formats[i];
                break;
            }
        }
        _format = chosen.format;

        uint modeCount = 0;
        api.vkGetPhysicalDeviceSurfacePresentModesKHR(_device.PhysicalDevice, _device.Surface, &modeCount, null).CheckResult();
        var modes = stackalloc VkPresentModeKHR[(int)modeCount];
        api.vkGetPhysicalDeviceSurfacePresentModesKHR(_device.PhysicalDevice, _device.Surface, &modeCount, modes).CheckResult();
        var immediate = false;
        var mailbox = false;
        for (var i = 0; i < modeCount; i++)
        {
            immediate |= modes[i] == VkPresentModeKHR.Immediate;
            mailbox |= modes[i] == VkPresentModeKHR.Mailbox;
        }
        var presentMode = VkPresentModeKHR.Fifo;
        if (_presentMode == VulkanPresentMode.Immediate && immediate) presentMode = VkPresentModeKHR.Immediate;
        else if (_presentMode != VulkanPresentMode.Fifo && mailbox) presentMode = VkPresentModeKHR.Mailbox;

        var extent = caps.currentExtent.width != uint.MaxValue
            ? caps.currentExtent
            : new VkExtent2D
            {
                width = Math.Clamp(Width, caps.minImageExtent.width, caps.maxImageExtent.width),
                height = Math.Clamp(Height, caps.minImageExtent.height, caps.maxImageExtent.height),
            };
        if (extent.width == 0 || extent.height == 0) extent = new VkExtent2D { width = Width, height = Height };
        var imageCount = caps.minImageCount + 1;
        if (caps.maxImageCount > 0) imageCount = Math.Min(imageCount, caps.maxImageCount);
        SupportsCapture = _allowCapture && (caps.supportedUsageFlags & VkImageUsageFlags.TransferSrc) != 0;
        var usage = VkImageUsageFlags.ColorAttachment | (SupportsCapture ? VkImageUsageFlags.TransferSrc : VkImageUsageFlags.None);
        var composite = (caps.supportedCompositeAlpha & VkCompositeAlphaFlagsKHR.Opaque) != 0
            ? VkCompositeAlphaFlagsKHR.Opaque
            : VkCompositeAlphaFlagsKHR.Inherit;
        var old = _swapchain;
        var info = new VkSwapchainCreateInfoKHR
        {
            surface = _device.Surface,
            minImageCount = imageCount,
            imageFormat = chosen.format,
            imageColorSpace = chosen.colorSpace,
            imageExtent = extent,
            imageArrayLayers = 1,
            imageUsage = usage,
            imageSharingMode = VkSharingMode.Exclusive,
            preTransform = caps.currentTransform,
            compositeAlpha = composite,
            presentMode = presentMode,
            clipped = true,
            oldSwapchain = old,
        };
        VkSwapchainKHR swapchain;
        _device.Api.vkCreateSwapchainKHR(&info, &swapchain).CheckResult();
        DestroyImages();
        if (old.IsNotNull) _device.Api.vkDestroySwapchainKHR(old);
        _swapchain = swapchain;
        Width = extent.width;
        Height = extent.height;

        uint count = 0;
        _device.Api.vkGetSwapchainImagesKHR(swapchain, &count, null).CheckResult();
        var images = stackalloc VkImage[(int)count];
        _device.Api.vkGetSwapchainImagesKHR(swapchain, &count, images).CheckResult();
        _images = new TextureResource[count];
        _renderFinished = new VkSemaphore[count];
        for (var i = 0; i < count; i++)
        {
            var texture = new TextureResource
            {
                Image = images[i],
                OwnsImage = false,
                Format = chosen.format,
                EngineFormat = VulkanFormats.FromVk(chosen.format),
                Aspect = VkImageAspectFlags.Color,
                Dimension = TextureDimension.D2,
                Width = extent.width,
                Height = extent.height,
                Depth = 1,
                MipLevels = 1,
                ArrayLayers = 1,
                Usage = TextureUsage.RenderAttachment | (SupportsCapture ? TextureUsage.CopySrc : TextureUsage.None),
            };
            texture.ResetStates(VkImageLayout.Undefined);
            texture.DefaultView = OffscreenTarget.CreateView(_device, images[i], chosen.format);
            texture.Default = new ViewResource
            {
                View = texture.DefaultView,
                Texture = texture,
                MipCount = 1,
                LayerCount = 1,
                Aspect = VkImageAspectFlags.Color,
                OwnsView = true,
            };
            _images[i] = texture;
            _renderFinished[i] = CreateSemaphore();
        }
        _outdated = false;
        _acquiredImage = false;
    }

    private VkSemaphore CreateSemaphore()
    {
        var info = new VkSemaphoreCreateInfo();
        VkSemaphore semaphore;
        _device.Api.vkCreateSemaphore(&info, &semaphore).CheckResult();
        return semaphore;
    }

    private void DestroyImages()
    {
        foreach (var image in _images) _device.Api.vkDestroyImageView(image.DefaultView);
        foreach (var semaphore in _renderFinished) _device.Api.vkDestroySemaphore(semaphore);
        _images = [];
        _renderFinished = [];
    }

    public void Dispose()
    {
        _device.Api.vkDeviceWaitIdle();
        DestroyImages();
        foreach (var semaphore in _acquired) _device.Api.vkDestroySemaphore(semaphore);
        if (_swapchain.IsNotNull) _device.Api.vkDestroySwapchainKHR(_swapchain);
    }
}
