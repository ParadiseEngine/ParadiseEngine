namespace Paradise.Cli.Test;

/// <summary><c>--deform-bones</c> and <c>--all-bones</c> override one <c>convert</c>; every other verb
/// takes <c>[convert] deform_bones_only</c> from the project (#354).</summary>
[NotInParallel]
public class ConvertVerbTests
{
    [Test]
    public async Task convert_takes_the_bone_flags_and_a_glb_passes_through_unchanged()
    {
        using var project = new TemporaryProject();
        var glb = Path.Combine(project.Root, "assets", "crate.glb");
        File.WriteAllBytes(glb, [1, 2, 3]);

        var deformOnly = BuildHost.Run(["assets", "convert", glb, "--deform-bones", "--project", project.Root]);
        var everyBone = BuildHost.Run(["assets", "convert", glb, "--all-bones", "--project", project.Root]);

        await Assert.That(deformOnly).IsEqualTo(0);
        await Assert.That(everyBone).IsEqualTo(0);
        await Assert.That(File.ReadAllBytes(glb)).IsEquivalentTo(new byte[] { 1, 2, 3 });
    }

    [Test]
    [Arguments("--deform-bones")]
    [Arguments("--all-bones")]
    public async Task another_verb_refuses_a_bone_flag(string flag)
    {
        using var project = new TemporaryProject();

        var exit = BuildHost.Run(["assets", "build", flag, "--project", project.Root]);

        await Assert.That(exit).IsNotEqualTo(0);
        await Assert.That(Directory.Exists(Path.Combine(project.Root, "build"))).IsFalse();
    }

    private sealed class TemporaryProject : IDisposable
    {
        public TemporaryProject()
        {
            Directory.CreateDirectory(Path.Combine(Root, "assets"));
            File.WriteAllText(Path.Combine(Root, "assets", "project.toml"), "name = \"game\"\nschema_version = 1\n");
        }

        public string Root { get; } = Path.Combine(Path.GetTempPath(), $"paradise_convert_verb_{Guid.NewGuid():N}");

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }
}
