using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Paradise.Architecture.Test;

/// <summary>Keeps <c>third_party/dawn</c>, the WebGPUSharp version it replaces and its build recipe in step.</summary>
public class VendoredDawnTests
{
    private const string Libraries = "third_party/dawn/win-x64";

    /// <remarks>The targets skip another version silently, which would put Dawn back on FXC.</remarks>
    [Test]
    public async Task the_vendored_library_replaces_the_referenced_webgpusharp()
    {
        var referenced = Match("src/Directory.Packages.props", "Include=\"WebGPUSharp\" Version=\"([^\"]+)\"");
        var replaced = Match("src/Rendering/Paradise.Rendering.WebGPU/buildTransitive/Paradise.Rendering.WebGPU.targets",
            "<ParadiseDawnWebGpuSharpVersion>([^<]+)<");
        using var pin = ReadJson("tools/dawn/dawn.json");

        await Assert.That(replaced).IsEqualTo(referenced);
        await Assert.That(pin.RootElement.GetProperty("webgpuSharp").GetString()).IsEqualTo(referenced);
    }

    [Test]
    public async Task the_vendored_library_is_the_pinned_commit_with_the_current_patches()
    {
        using var pin = ReadJson("tools/dawn/dawn.json");
        using var build = ReadJson($"{Libraries}/dawn-dxc.json");
        var patches = Directory.EnumerateFiles(Path.Combine(Repository.Root, "tools/dawn/patches"), "*.patch")
            .Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal).ToArray();
        var built = build.RootElement.GetProperty("patches").EnumerateArray().Select(patch => patch.GetString()!).ToArray();

        await Assert.That(build.RootElement.GetProperty("commit").GetString())
            .IsEqualTo(pin.RootElement.GetProperty("commit").GetString());
        await Assert.That(string.Join('\n', built)).IsEqualTo(string.Join('\n', patches));
    }

    [Test]
    [Arguments("webgpu_dawn.dll")]
    [Arguments("dxcompiler.dll")]
    public async Task the_vendored_files_are_the_ones_the_build_recorded(string name)
    {
        using var build = ReadJson($"{Libraries}/dawn-dxc.json");
        var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(Repository.Root, Libraries, name))));
        await Assert.That(hash).IsEqualTo(build.RootElement.GetProperty("sha256").GetProperty(name).GetString());
    }

    private static string Match(string file, string pattern) => Regex.Match(Repository.ReadText(file), pattern).Groups[1].Value;

    private static JsonDocument ReadJson(string file) => JsonDocument.Parse(Repository.ReadText(file));
}
