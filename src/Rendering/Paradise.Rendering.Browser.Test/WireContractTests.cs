using System.Text.RegularExpressions;

namespace Paradise.Rendering.Browser.Test;

/// <summary>Keeps paradise-webgpu.js's frame decoder in step with the managed encoder.</summary>
/// <remarks>RenderCommandKind values and the record strides are a wire contract with the JS shim; a
/// reordered enum or a resized record would otherwise decode the wrong command silently.</remarks>
public partial class WireContractTests
{
    private static readonly string s_script = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "paradise-webgpu.js"));

    [Test]
    public async Task every_command_kind_has_a_decoder_case_with_its_value()
    {
        // Each decoder case is labelled with the member it decodes: `case 5: { // SetBindGroup`.
        var decoded = DecoderCase().Matches(s_script)
            .ToDictionary(match => match.Groups["name"].Value, match => int.Parse(match.Groups["value"].Value, System.Globalization.CultureInfo.InvariantCulture), StringComparer.Ordinal);

        var mismatches = Enum.GetValues<RenderCommandKind>()
            .Where(kind => !decoded.TryGetValue(kind.ToString(), out var value) || value != (int)kind)
            .Select(kind => $"{kind} = {(int)kind}, decoder: {(decoded.TryGetValue(kind.ToString(), out var value) ? value : "missing")}")
            .ToArray();

        await Assert.That(mismatches).IsEmpty();
    }

    [Test]
    public async Task record_strides_match()
    {
        await Assert.That(Constant("PASS_STRIDE")).IsEqualTo(BrowserFrameLayout.PassStride);
        await Assert.That(Constant("OP_STRIDE")).IsEqualTo(BrowserFrameLayout.OpStride);
        await Assert.That(Constant("COLORS_OFFSET")).IsEqualTo(BrowserFrameLayout.ColorsOffset);
        await Assert.That(Constant("COLOR_STRIDE")).IsEqualTo(BrowserFrameLayout.ColorStride);
    }

    /// <summary>Every color attachment a pass may declare fits in its record.</summary>
    [Test]
    public async Task a_pass_record_holds_every_color_attachment()
    {
        var end = BrowserFrameLayout.ColorsOffset + RenderPassDesc.MaxColorAttachments * BrowserFrameLayout.ColorStride;
        await Assert.That(end).IsLessThanOrEqualTo(BrowserFrameLayout.PassStride);
    }

    /// <summary>The shim builds one fragment target per format the pipeline names.</summary>
    [Test]
    public async Task pipelines_name_every_color_target()
    {
        await Assert.That(s_script).Contains("(d.colorFormats ?? [])");
        await Assert.That(s_script).DoesNotContain("d.colorFormat ");
    }

    /// <summary>The pipeline descriptor names the cull mode the way the shim and WebGPU read it (#355).</summary>
    [Test]
    [Arguments(CullMode.None, "none")]
    [Arguments(CullMode.Front, "front")]
    [Arguments(CullMode.Back, "back")]
    public async Task pipeline_primitive_state_carries_the_cull_mode(CullMode cull, string expected)
    {
        await Assert.That(PipelineJson.CullModeName(cull)).IsEqualTo(expected);
        await Assert.That(s_script).Contains("cullMode: d.cullMode ?? 'none'");
    }

    /// <summary>The pipeline descriptor names the winding the way the shim and WebGPU read it (#387).</summary>
    [Test]
    [Arguments(FrontFace.CounterClockwise, "ccw")]
    [Arguments(FrontFace.Clockwise, "cw")]
    public async Task pipeline_primitive_state_carries_the_front_face(FrontFace frontFace, string expected)
    {
        await Assert.That(PipelineJson.FrontFaceName(frontFace)).IsEqualTo(expected);
        await Assert.That(s_script).Contains("frontFace: d.frontFace ?? 'ccw'");
    }

    private static int Constant(string name)
    {
        var match = Regex.Match(s_script, $@"const {name} = (\d+);", RegexOptions.CultureInvariant);
        return match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : -1;
    }

    [GeneratedRegex(@"case (?<value>\d+):\s*\{?\s*// (?<name>[A-Za-z]+)", RegexOptions.CultureInvariant)]
    private static partial Regex DecoderCase();
}
