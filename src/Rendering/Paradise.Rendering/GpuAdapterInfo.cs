using System;

namespace Paradise.Rendering;

/// <summary>What kind of device an adapter is, as its backend reports it.</summary>
public enum GpuAdapterType
{
    /// <summary>The backend reports no type, or one it cannot name.</summary>
    Unknown,

    /// <summary>A GPU of its own.</summary>
    Discrete,

    /// <summary>A GPU that shares the processor's memory.</summary>
    Integrated,

    /// <summary>A GPU in a virtual machine (Vulkan's <c>VIRTUAL_GPU</c>): hardware or not, as its host decides.</summary>
    Virtual,

    /// <summary>The processor: a software rasterizer such as WARP, lavapipe or SwiftShader.</summary>
    Cpu,
}

/// <summary>The adapter a renderer runs on, for logs, reports and the test runs that must not pass on a software
/// rasterizer (<c>PARADISE_REQUIRE_GPU=hardware</c>).</summary>
/// <param name="Backend">The backend and the graphics API under it, such as <c>Dawn on D3D12</c> or <c>Vulkan</c>.</param>
/// <param name="Name">The adapter's name, such as <c>AMD Radeon RX 6900 XT</c> or <c>Microsoft Basic Render Driver</c>.</param>
/// <param name="Driver">The driver's name and version as the backend gives them; empty where it gives none.</param>
/// <param name="Type">The backend's own word on what the adapter is.</param>
public sealed record GpuAdapterInfo(string Backend, string Name, string Driver, GpuAdapterType Type)
{
    // Names and drivers of the software rasterizers a desktop can hand out, for an adapter whose type says nothing.
    private static readonly string[] s_softwareNames =
    [
        "llvmpipe", "lavapipe", "softpipe", "swiftshader", "microsoft basic render driver", "warp", "swrast",
        "software rasterizer", "software adapter",
    ];

    /// <summary>Whether the adapter renders on the processor.</summary>
    /// <remarks><see cref="Type"/> decides where it says <see cref="GpuAdapterType.Cpu"/>, <see cref="GpuAdapterType.Discrete"/>
    /// or <see cref="GpuAdapterType.Integrated"/>. A <see cref="GpuAdapterType.Virtual"/> or <see cref="GpuAdapterType.Unknown"/>
    /// one is software only where <see cref="Name"/> or <see cref="Driver"/> names a known software rasterizer.</remarks>
    public bool IsSoftware => Type switch
    {
        GpuAdapterType.Cpu => true,
        GpuAdapterType.Discrete or GpuAdapterType.Integrated => false,
        _ => NamesSoftware(Name) || NamesSoftware(Driver),
    };

    /// <summary>Whether <paramref name="text"/> holds the name of a known software rasterizer (WARP, llvmpipe, lavapipe,
    /// SwiftShader and their like), whatever its case.</summary>
    public static bool NamesSoftware(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var name in s_softwareNames)
        {
            var at = text.IndexOf(name, StringComparison.OrdinalIgnoreCase);
            // A whole word, so that "warp" does not find itself inside another name.
            while (at >= 0)
            {
                var end = at + name.Length;
                if ((at == 0 || !char.IsLetterOrDigit(text[at - 1])) && (end == text.Length || !char.IsLetterOrDigit(text[end])))
                    return true;
                at = text.IndexOf(name, at + 1, StringComparison.OrdinalIgnoreCase);
            }
        }
        return false;
    }

    /// <summary>One line: the backend, the adapter, its driver, its type and whether it counts as software.</summary>
    public override string ToString() =>
        $"{Backend}, {Name}{(Driver.Length > 0 ? $", driver {Driver}" : "")}, {Type}, {(IsSoftware ? "software" : "hardware")}";
}
