// The one implementation of the WGSL fix-ups the Slang build applies after slangc: Slang.targets
// compiles this file into its PatchShadowDepthTextureWgsl task, and Paradise.Rendering.ShaderReload
// links it (defining PARADISE_SHADER_RELOAD, which leaves the MSBuild task out), so a shader compiled
// at run time is patched exactly as the build patches it. Both packages that ship Slang.targets ship
// this file beside it.
#nullable enable

using System;
using System.IO;
using System.Text.RegularExpressions;

namespace Paradise.Slang;

/// <summary>Corrects the pinned compiler's shadow-map declaration and scalar loads for WGSL comparison sampling.</summary>
/// <remarks>shadowTexture must be texture_depth_2d_array rather than texture_2d_array&lt;f32&gt;. The textual guard
/// rejects comparison-sampling output with no texture_depth_2d_array text; it does not prove that every comparison
/// call uses a patched shadow texture.</remarks>
internal static class ShadowDepthTextureWgslPatch
{
    /// <summary>The patched WGSL; <paramref name="wgsl"/> itself when nothing needs patching.</summary>
    /// <exception cref="InvalidOperationException">The output samples by comparison but declares no depth texture.</exception>
    public static string Apply(string wgsl, string fileName)
    {
        var patched = Regex.Replace(wgsl,
            @"(var\s+shadowTexture(?:_\d+)?\s*:\s*)texture_2d_array<f32>",
            "$1texture_depth_2d_array");
        // A sampled texture load yields vec4, but a depth load yields f32. Slang emits
        // .x for Texture2DArray<float>; remove it only from this patched texture's loads.
        for (var start = patched.IndexOf("textureLoad(", StringComparison.Ordinal); start >= 0;
             start = patched.IndexOf("textureLoad(", start + 1, StringComparison.Ordinal))
        {
            var end = start + "textureLoad".Length;
            var nesting = 0;
            do
            {
                if (patched[end] == '(') nesting++;
                if (patched[end] == ')') nesting--;
                end++;
            } while (end < patched.Length && nesting > 0);
            var comma = patched.IndexOf(',', start);
            // Substring, not a span: the build's task factory may compile this against netstandard2.0.
#pragma warning disable CA1846
            if (comma > start && comma < end &&
                Regex.IsMatch(patched.Substring(start, comma - start), @"\bshadowTexture(?:_\d+)?\b") &&
#pragma warning restore CA1846
                end + 1 < patched.Length && patched[end] == '.' && patched[end + 1] == 'x')
                patched = patched.Remove(end, 2);
        }
        if (patched.Contains("textureSampleCompareLevel(") && !patched.Contains("texture_depth_2d_array"))
            throw new InvalidOperationException(
                "Shadow comparison sampling present but no texture_depth_2d_array shadow texture after patch: " + fileName);
        return patched;
    }

    /// <summary>Patches <paramref name="wgslFile"/> in place, writing it only when the patch changes it.</summary>
    public static void ApplyToFile(string wgslFile)
    {
        if (!File.Exists(wgslFile)) return;
        var code = File.ReadAllText(wgslFile);
        var patched = Apply(code, wgslFile);
        if (!string.Equals(patched, code, StringComparison.Ordinal))
            File.WriteAllText(wgslFile, patched);
    }
}

#if !PARADISE_SHADER_RELOAD
/// <summary>The build's step: patches one compiled WGSL file in place.</summary>
public sealed class PatchShadowDepthTextureWgsl : Microsoft.Build.Utilities.Task
{
    [Microsoft.Build.Framework.Required]
    public string WgslFile { get; set; } = string.Empty;

    public override bool Execute()
    {
        try
        {
            ShadowDepthTextureWgslPatch.ApplyToFile(WgslFile);
            return true;
        }
        catch (InvalidOperationException error)
        {
            Log.LogError(error.Message);
            return false;
        }
    }
}
#endif
