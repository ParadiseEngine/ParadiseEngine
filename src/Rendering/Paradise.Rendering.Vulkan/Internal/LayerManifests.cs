using System.IO;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>Tells the loader's message about a layer manifest it skips from the same message about a driver's.</summary>
/// <remarks>Programs register layers for every Vulkan process, and a manifest can be missing or closed to this one. The
/// loader reports each it cannot open as an error, in the same words for a layer, which it does without, and for a driver,
/// whose loss matters; only the path differs. On Windows it takes most layers' paths from the registry keys read here; a
/// layer it finds elsewhere, or on another system, stays an error.</remarks>
internal static class LayerManifests
{
    private const string OpenFailure = "loader_get_json: Failed to open JSON file ";

    private static readonly string[] s_keys =
        [@"SOFTWARE\Khronos\Vulkan\ImplicitLayers", @"SOFTWARE\Khronos\Vulkan\ExplicitLayers"];

    /// <summary>The manifest <paramref name="message"/> says the loader could not open, or null for any other message.</summary>
    public static string? UnopenedManifest(string message) =>
        message.StartsWith(OpenFailure, StringComparison.Ordinal) ? message[OpenFailure.Length..] : null;

    /// <summary>Whether <paramref name="path"/> is registered as a layer's manifest.</summary>
    public static bool IsRegistered(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        foreach (var name in s_keys)
        {
            if (Lists(Registry.LocalMachine, name, path) || Lists(Registry.CurrentUser, name, path)) return true;
        }

        return false;
    }

    /// <remarks>The driver's callback must not throw, and the loader passes over a key it may not read, so this does.</remarks>
    [SupportedOSPlatform("windows")]
    private static bool Lists(RegistryKey hive, string name, string path)
    {
        try
        {
            using var key = hive.OpenSubKey(name);
            // The loader reads the values that are 0; any other turns the layer off.
            return key?.GetValue(path) is 0;
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or IOException)
        {
            return false;
        }
    }
}
