namespace Paradise.Rendering.Vulkan;

/// <summary>Contains a top-down, tightly packed four-channel byte frame and its dimensions.</summary>
/// <remarks>Channel order follows the renderer's color format: B8G8R8A8 for a headless target.</remarks>
public readonly record struct ColorReadback(byte[] Pixels, uint Width, uint Height);
