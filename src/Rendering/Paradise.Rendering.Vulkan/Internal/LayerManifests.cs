using System.IO;
using System.Security;
using Microsoft.Win32;

namespace Paradise.Rendering.Vulkan.Internal;

/// <summary>Tells the loader's message about a layer manifest it skips from the same message about a driver's.</summary>
/// <remarks>An uninstalled program can leave its layers registered. The loader reports each manifest it cannot open as an
/// error, in the same words for a layer, which it does without, and for a driver, whose loss matters; only the path
/// differs. On Windows it takes the layers' paths from the registry keys read here. Elsewhere it lists directories, which
/// name no file that is gone, so nothing is recognised.</remarks>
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
        try
        {
            foreach (var name in s_keys)
            {
                using var user = Registry.CurrentUser.OpenSubKey(name);
                using var machine = Registry.LocalMachine.OpenSubKey(name);
                // The loader reads the values that are 0; any other turns the layer off.
                if (user?.GetValue(path) is 0 || machine?.GetValue(path) is 0) return true;
            }
        }
        catch (Exception error) when (error is SecurityException or UnauthorizedAccessException or IOException)
        {
            // The driver's callback must not throw; an unreadable registry leaves the message an error.
        }

        return false;
    }
}
