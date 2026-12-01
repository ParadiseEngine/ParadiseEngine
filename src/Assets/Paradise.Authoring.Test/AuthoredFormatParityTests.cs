using System.Numerics;
using System.Text.Json;
using Paradise.Assets.Documents;
using TUnit.Assertions.Enums;

namespace Paradise.Authoring.Test;

/// <summary>One [Authored] record materializes from the baked JSON contract and from canonical TOML through
/// the same generated reader (#268).</summary>
public class AuthoredFormatParityTests
{
    private const string PartsId = "d0000000-0000-4000-8000-000000000010";

    private const string Source = $$"""
        using System.Collections.Generic;
        using System.Numerics;
        using System.Runtime.InteropServices;
        using Paradise.Authoring;
        using Paradise.Export.Data;

        [assembly: AuthoredRegistry]

        namespace Game;

        public enum Mode { Idle = 0, Chase = 1, Flee = 2 }

        public sealed record Part
        {
            public float Weight { get; set; } = 1f;
            public string Tag { get; set; } = "";
        }

        [Guid("{{PartsId}}")]
        [Authored]
        public sealed record Rig
        {
            public Mode Mode { get; set; } = Mode.Idle;
            public int Count { get; set; } = 7;
            public long Big { get; set; }
            public bool Armed { get; set; }
            public double Precise { get; set; }
            public System.Guid Owner { get; set; }
            public Vector2 Spot { get; set; }
            public Vector3 Home { get; set; }
            public Quaternion Facing { get; set; } = Quaternion.Identity;
            public Vector4 Tint { get; set; }
            public Color32 Paint { get; set; }
            public Part Body { get; set; } = new();
            public List<Part> Parts { get; set; } = new();
            public List<float> Offsets { get; set; } = new();
            public string[] Names { get; set; } = [];
            public float Untouched { get; set; } = 9.5f;
        }
        """;

    private const string Json = """
        {
            "Mode": "Flee",
            "Count": 3,
            "Big": 9007199254740993,
            "Armed": true,
            "Precise": 0.125,
            "Owner": "a0000000-0000-4000-8000-0000000000aa",
            "Spot": [1.5, 2.5],
            "Home": [1, 2, 3],
            "Facing": [0, 0.7071068, 0, 0.7071068],
            "Tint": {"r": 0.25, "g": 0.5, "b": 0.75, "a": 1},
            "Paint": {"r": 1, "g": 0, "b": 0, "a": 1},
            "Body": {"Weight": 12.5, "Tag": "fin"},
            "Parts": [{"Weight": 2, "Tag": "left"}, {"Weight": 3.5, "Tag": "right"}],
            "Offsets": [0.1, 0.2, 0.3],
            "Names": ["a", "b"]
        }
        """;

    // The same payload as authored TOML: integers where JSON has whole numbers, inline tables for colors,
    // a [table] for the composed group and [[tables]] for the composed list.
    private const string Toml = """
        Mode = "Flee"
        Count = 3
        Big = 9007199254740993
        Armed = true
        Precise = 0.125
        Owner = "a0000000-0000-4000-8000-0000000000aa"
        Spot = [1.5, 2.5]
        Home = [1, 2, 3]
        Facing = [0.0, 0.7071068, 0.0, 0.7071068]
        Tint = { r = 0.25, g = 0.5, b = 0.75, a = 1.0 }
        Paint = { r = 1, g = 0, b = 0, a = 1 }
        Offsets = [0.1, 0.2, 0.3]
        Names = ["a", "b"]

        [Body]
        Weight = 12.5
        Tag = "fin"

        [[Parts]]
        Weight = 2
        Tag = "left"

        [[Parts]]
        Weight = 3.5
        Tag = "right"
        """;

    private static object? Prop(object target, string name) => target.GetType().GetProperty(name)!.GetValue(target);

    private static async Task AssertRig(object rig)
    {
        await Assert.That(Prop(rig, "Mode")!.ToString()).IsEqualTo("Flee");
        await Assert.That((int)Prop(rig, "Count")!).IsEqualTo(3);
        await Assert.That((long)Prop(rig, "Big")!).IsEqualTo(9007199254740993L);
        await Assert.That((bool)Prop(rig, "Armed")!).IsTrue();
        await Assert.That((double)Prop(rig, "Precise")!).IsEqualTo(0.125);
        await Assert.That((Guid)Prop(rig, "Owner")!).IsEqualTo(new Guid("a0000000-0000-4000-8000-0000000000aa"));
        await Assert.That((Vector2)Prop(rig, "Spot")!).IsEqualTo(new Vector2(1.5f, 2.5f));
        await Assert.That((Vector3)Prop(rig, "Home")!).IsEqualTo(new Vector3(1f, 2f, 3f));
        await Assert.That(((Quaternion)Prop(rig, "Facing")!).Y).IsEqualTo(0.7071068f);
        await Assert.That((Vector4)Prop(rig, "Tint")!).IsEqualTo(new Vector4(0.25f, 0.5f, 0.75f, 1f));
        await Assert.That(((Paradise.Export.Data.Color32)Prop(rig, "Paint")!).R).IsEqualTo(1f);
        var body = Prop(rig, "Body")!;
        await Assert.That((float)Prop(body, "Weight")!).IsEqualTo(12.5f);
        await Assert.That((string)Prop(body, "Tag")!).IsEqualTo("fin");
        var parts = ((System.Collections.IList)Prop(rig, "Parts")!).Cast<object>().ToArray();
        await Assert.That(parts.Select(part => (string)Prop(part, "Tag")!)).IsEquivalentTo(["left", "right"], CollectionOrdering.Matching);
        await Assert.That(parts.Select(part => (float)Prop(part, "Weight")!)).IsEquivalentTo([2f, 3.5f], CollectionOrdering.Matching);
        await Assert.That((List<float>)Prop(rig, "Offsets")!).IsEquivalentTo([0.1f, 0.2f, 0.3f], CollectionOrdering.Matching);
        await Assert.That((string[])Prop(rig, "Names")!).IsEquivalentTo(["a", "b"], CollectionOrdering.Matching);
        await Assert.That((float)Prop(rig, "Untouched")!).IsEqualTo(9.5f);
    }

    [Test]
    public async Task a_record_reads_the_same_from_json_and_from_canonical_toml()
    {
        var registry = AuthoredRegistryHarness.Compile(Source);
        using var json = JsonDocument.Parse(Json);
        var model = ConfigDocument.Parse(Toml, "rig.toml");

        await Assert.That(registry.TryRead(new Guid(PartsId), json.RootElement.Clone(), out var fromJson)).IsTrue();
        await Assert.That(registry.TryRead(new Guid(PartsId), new CanonicalAuthoredValue(model), out var fromToml)).IsTrue();
        await Assert.That(registry.TryReadByType("Game.Rig", new CanonicalAuthoredValue(model), out var byType)).IsTrue();

        await AssertRig(fromJson!);
        await AssertRig(fromToml!);
        await AssertRig(byType!);
    }

    /// <summary>The generated registry walks the TOML value itself rather than converting it to JSON: a float
    /// JSON cannot carry still reads.</summary>
    [Test]
    public async Task the_generated_registry_reads_toml_directly_not_through_json()
    {
        var registry = AuthoredRegistryHarness.Compile(Source);
        var model = ConfigDocument.Parse("Precise = inf", "rig.toml");

        await Assert.That(() => AuthoredValues.ToJson(new CanonicalAuthoredValue(model))).Throws<ArgumentException>();
        await Assert.That(registry.TryRead(new Guid(PartsId), new CanonicalAuthoredValue(model), out var rig)).IsTrue();
        await Assert.That((double)Prop(rig!, "Precise")!).IsEqualTo(double.PositiveInfinity);
    }

    /// <summary>A bad scalar fails with the same exception type from TOML as from JSON, so a caller that
    /// catches one handles both formats alike.</summary>
    [Test]
    public async Task a_bad_scalar_fails_the_same_way_from_json_and_from_toml()
    {
        var model = ConfigDocument.Parse("""
            Big = 3000000000
            Negative = -1
            Fraction = 1.5
            Text = "seven"
            """, "bad.toml");
        using var json = JsonDocument.Parse("""{"Big": 3000000000, "Negative": -1, "Fraction": 1.5, "Text": "seven"}""");
        var toml = new CanonicalAuthoredValue(model).Properties.ToDictionary(pair => pair.Key, pair => pair.Value);
        JsonAuthoredValue Json(string name) => new(json.RootElement.GetProperty(name));

        await Assert.That(() => Json("Big").GetInt32()).Throws<FormatException>();
        await Assert.That(() => toml["Big"].GetInt32()).Throws<FormatException>();
        await Assert.That(() => Json("Negative").GetUInt32()).Throws<FormatException>();
        await Assert.That(() => toml["Negative"].GetUInt32()).Throws<FormatException>();
        await Assert.That(() => Json("Negative").GetUInt64()).Throws<FormatException>();
        await Assert.That(() => toml["Negative"].GetUInt64()).Throws<FormatException>();
        await Assert.That(() => Json("Fraction").GetInt64()).Throws<FormatException>();
        await Assert.That(() => toml["Fraction"].GetInt64()).Throws<FormatException>();
        await Assert.That(() => Json("Text").GetInt32()).Throws<InvalidOperationException>();
        await Assert.That(() => toml["Text"].GetInt32()).Throws<InvalidOperationException>();
        await Assert.That(toml["Big"].GetInt64()).IsEqualTo(3000000000L);
        await Assert.That(toml["Big"].GetUInt32()).IsEqualTo(3000000000u);
    }

    /// <summary>A hand-written registry that only reads JSON still accepts a TOML payload: the interface's
    /// default converts it.</summary>
    [Test]
    public async Task a_hand_written_json_registry_reads_toml_through_the_default_conversion()
    {
        var registry = (IAuthoredComponentRegistry)new JsonOnlyRegistry();
        var model = ConfigDocument.Parse("""
            Speed = 4
            Name = "ledge"
            Tags = ["a", "b"]
            [Grip]
            Strength = 0.5
            """, "ledge.toml");

        await Assert.That(registry.TryRead(JsonOnlyRegistry.Id, new CanonicalAuthoredValue(model), out var component)).IsTrue();

        var json = (string)component!;
        using var document = JsonDocument.Parse(json);
        await Assert.That(document.RootElement.GetProperty("Speed").GetInt64()).IsEqualTo(4L);
        await Assert.That(document.RootElement.GetProperty("Name").GetString()).IsEqualTo("ledge");
        await Assert.That(document.RootElement.GetProperty("Tags").GetArrayLength()).IsEqualTo(2);
        await Assert.That(document.RootElement.GetProperty("Grip").GetProperty("Strength").GetDouble()).IsEqualTo(0.5);
    }

    private sealed class JsonOnlyRegistry : IAuthoredComponentRegistry
    {
        public static readonly Guid Id = new("e0000000-0000-4000-8000-000000000001");

        public IReadOnlyCollection<Guid> ComponentIds { get; } = [Id];

        public bool TryRead(Guid id, JsonElement data, out object? component)
        {
            component = id == Id ? data.GetRawText() : null;
            return component is not null;
        }

        public bool TryReadByType(string fullTypeName, JsonElement data, out object? component)
        {
            component = null;
            return false;
        }
    }
}

/// <summary>Compiles a snippet with the authoring generators and returns its registry.</summary>
internal static class AuthoredRegistryHarness
{
    public static IAuthoredComponentRegistry Compile(string source)
    {
        var (registry, diagnostics) = AuthoredReaderTests.Run(source);
        return registry as IAuthoredComponentRegistry
            ?? throw new InvalidOperationException("no registry was generated:\n" + string.Join("\n", diagnostics));
    }
}
