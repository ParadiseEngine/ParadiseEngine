using System.Text.RegularExpressions;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The PBR shader API (#554): the headers declare what the current version's record lists, a compiled
/// program carries the version it was compiled against, registration refuses another version before any layout
/// check, and the only deprecated shims are the current version's (shader API 5 has none).</summary>
public partial class ShaderApiTests
{
    /// <summary>The headers, SHADER_API.md and the version records, copied beside the tests by the project.</summary>
    private static string ApiFiles => Path.Combine(AppContext.BaseDirectory, "ShaderApi");

    private static ShaderProgramDesc Fixture(string name) =>
        ShaderProgramLoader.Load(typeof(ShaderApiTests).Assembly, "Shaders." + name);

    private static Dictionary<string, SortedSet<string>> HeaderDeclarations() =>
        Directory.GetFiles(Path.Combine(ApiFiles, "Common"), "*.slang").ToDictionary(
            file => Path.GetFileName(file),
            file => ShaderApiDeclarations.Extract(File.ReadAllText(file)),
            StringComparer.Ordinal);

    [Test]
    public async Task every_name_of_the_current_api_is_declared_by_its_header_as_recorded()
    {
        var record = Path.Combine(ApiFiles, "Records", $"v{PbrShaderApi.Version}.txt");
        var headers = HeaderDeclarations();
        if (!File.Exists(record))
        {
            var candidates = headers.SelectMany(header => header.Value.Select(declaration => $"{header.Key}: {declaration}"));
            Assert.Fail($"Shader API {PbrShaderApi.Version} has no record, Shaders/ShaderApi/v{PbrShaderApi.Version}.txt. " +
                "Record the declarations a game shader may use, from these:\n" + string.Join("\n", candidates));
        }

        var entries = File.ReadAllLines(record).Where(line => line.Length > 0 && !line.StartsWith("//", StringComparison.Ordinal)).ToArray();
        var missing = new List<string>();
        foreach (var entry in entries)
        {
            var separator = entry.IndexOf(": ", StringComparison.Ordinal);
            var header = entry[..separator];
            var declaration = entry[(separator + 2)..];
            if (!headers.TryGetValue(header, out var declared) || !declared.Contains(declaration)) missing.Add(entry);
        }

        if (missing.Count > 0)
        {
            Assert.Fail($"The headers no longer declare these names of shader API {PbrShaderApi.Version} as recorded:\n" +
                string.Join("\n", missing) + "\n" +
                "Changing or removing a name of the API is a new version: bump PARADISE_PBR_SHADER_API (Common/shaderApi.slang) " +
                "and PbrShaderApi.Version, keep the old name for that version as a [deprecated(\"shader API N: ...\")] shim where " +
                "one can be written, add the version's changelog entry to SHADER_API.md, and record the new API as " +
                "Shaders/ShaderApi/vN.txt. A record is never edited once merged, except to add names.");
        }

        await Assert.That(entries.Length).IsGreaterThan(0);
    }

    [Test]
    public async Task the_headers_declare_the_version_the_engine_checks_and_the_changelog_describes()
    {
        var header = File.ReadAllText(Path.Combine(ApiFiles, "Common", "shaderApi.slang"));
        var defined = VersionDefine().Match(header);
        await Assert.That(defined.Success).IsTrue();
        await Assert.That(int.Parse(defined.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo(PbrShaderApi.Version);

        var changelog = File.ReadAllText(Path.Combine(ApiFiles, "SHADER_API.md"));
        await Assert.That(changelog).Contains($"\n### Version {PbrShaderApi.Version}\n");
    }

    /// <summary>A replaced name stays for one version: every shim says which version replaced its name, and a bump
    /// fails here until the last version's shims are gone.</summary>
    [Test]
    public async Task the_deprecated_shims_are_those_of_the_current_version()
    {
        var shims = Directory.GetFiles(Path.Combine(ApiFiles, "Common"), "*.slang")
            .SelectMany(file => Deprecated().Matches(File.ReadAllText(file)).Select(match => (File: Path.GetFileName(file), Message: match.Groups[1].Value)))
            .ToArray();
        var stale = shims.Where(shim => !shim.Message.StartsWith($"shader API {PbrShaderApi.Version}: ", StringComparison.Ordinal)).ToArray();

        await Assert.That(stale.Select(shim => $"{shim.File}: {shim.Message}")).IsEmpty();
    }

    [Test]
    public async Task programs_compiled_against_the_headers_record_their_version()
    {
        await Assert.That(PbrShaderApi.VersionOf(Fixture("waterFixture"))).IsEqualTo(PbrShaderApi.Version);
        await Assert.That(PbrShaderApi.VersionOf(Fixture("instancedMaterialFixture"))).IsEqualTo(PbrShaderApi.Version);
        await Assert.That(PbrShaderApi.VersionOf(ShaderPrograms.Load(MaterialPrograms.RecordProgram))).IsEqualTo(PbrShaderApi.Version);
        await Assert.That(PbrShaderApi.VersionOf(ShaderPrograms.Load("Shaders.pbr"))).IsEqualTo(PbrShaderApi.Version);
        // A program that does not include the material block records nothing.
        await Assert.That(Fixture("gpuTablesFixture").ShaderApis).IsEmpty();
    }

    [Test]
    public async Task a_program_of_the_engine_version_registers()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);

        await Assert.That(pbr.RegisterMaterialProgram(Fixture("surfaceFixture"))).IsEqualTo(1);
        await Assert.That(pbr.RegisterMaterialProgram(Fixture("waterFixture"))).IsEqualTo(2);
    }

    /// <summary>The refusal comes before the layout checks, whose messages name an offset or a binding rather than the
    /// stale headers: the program here also has a frame binding of the wrong type.</summary>
    [Test]
    [Arguments(PbrShaderApi.Version - 1)]
    [Arguments(PbrShaderApi.Version + 1)]
    [Arguments(null)]
    public async Task a_program_of_another_version_or_none_is_refused_before_the_layout_checks(int? version)
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var fixture = Fixture("surfaceFixture");
        var groups = fixture.Layout.Groups
            .Select(group => group.GroupIndex != 1 ? group : group with
            {
                Entries = [group.Entries[0] with { Type = BindingResourceType.ReadonlyStorageBuffer }, .. group.Entries[1..]],
            })
            .ToArray();
        var stale = fixture with
        {
            Layout = fixture.Layout with { Groups = groups },
            ShaderApis = version is { } number
                ? new Dictionary<string, int> { [PbrShaderApi.Name] = number }
                : new Dictionary<string, int>(),
        };

        var refusal = await Assert.That(() => pbr.RegisterMaterialProgram(stale)).Throws<InvalidOperationException>();
        var message = refusal!.Message;
        await Assert.That(message).Contains(version is { } older ? $"PBR shader API {older}," : "no PBR shader API version");
        await Assert.That(message).Contains($"this renderer is PBR shader API {PbrShaderApi.Version}");
        await Assert.That(message).Contains("Rebuild the shader against this Paradise.Rendering.Pbr package's headers");
        await Assert.That(message).Contains("'Shaders.surfaceFixture'");
        await Assert.That(pbr.CustomProgramCountForTest).IsEqualTo(0);

        // The same program at the engine's version reaches the layout check.
        var layoutRefusal = await Assert.That(() => pbr.RegisterMaterialProgram(stale with { ShaderApis = fixture.ShaderApis }))
            .Throws<InvalidOperationException>();
        await Assert.That(layoutRefusal!.Message).Contains("not layout-compatible");
    }

    [GeneratedRegex(@"#define\s+PARADISE_PBR_SHADER_API\s+(\d+)")]
    private static partial Regex VersionDefine();

    [GeneratedRegex(@"\[deprecated\(""([^""]*)""\)\]")]
    private static partial Regex Deprecated();
}
