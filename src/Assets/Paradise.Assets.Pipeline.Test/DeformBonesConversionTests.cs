using System.Text.Json.Nodes;

using Paradise.Assets.Gltf.Test;
using Paradise.Assets.Project;

using Zio.FileSystems;

namespace Paradise.Assets.Pipeline.Test;

/// <summary><c>[convert] deform_bones_only</c> and <c>convert --deform-bones</c> drop a <c>.blend</c>'s control bones, and the GLB's stamp records the choice (#354).</summary>
/// <remarks>The Blender cases skip where no Blender is installed.</remarks>
[NotInParallel]
public class DeformBonesConversionTests
{
    private static readonly BlenderModelConverter.SourceStamp s_stamp = new("abc123", BlenderModelConverter.ConverterVersion, "Blender 4.4.0", []);

    /// <summary>An armature with deform bones <c>root</c> and <c>spine</c> and non-deform control bones
    /// <c>ik_target</c> and <c>pole</c>, and a quad skinned to the deform bones; <c>argv</c> after <c>--</c> is the output path.</summary>
    private const string BuildScript = """
        import sys
        import bpy
        out = sys.argv[sys.argv.index('--') + 1:][0]
        bpy.ops.wm.read_factory_settings(use_empty=True)
        armature = bpy.data.armatures.new('Rig')
        rig = bpy.data.objects.new('Rig', armature)
        bpy.context.scene.collection.objects.link(rig)
        bpy.context.view_layer.objects.active = rig
        bpy.ops.object.mode_set(mode='EDIT')
        def bone(name, head, tail, parent=None, deform=True):
            edit = armature.edit_bones.new(name)
            edit.head = head
            edit.tail = tail
            if parent:
                edit.parent = armature.edit_bones[parent]
            edit.use_deform = deform
        bone('root', (0, 0, 0), (0, 0, 1))
        bone('spine', (0, 0, 1), (0, 0, 2), 'root')
        bone('ik_target', (1, 0, 0), (1, 0, 1), 'root', deform=False)
        bone('pole', (0, 1, 1), (0, 1, 2), 'spine', deform=False)
        bpy.ops.object.mode_set(mode='OBJECT')
        mesh = bpy.data.meshes.new('Body')
        mesh.from_pydata([(0, 0, 0), (0.5, 0, 0), (0, 0, 2), (0.5, 0, 2)], [], [(0, 1, 3, 2)])
        body = bpy.data.objects.new('Body', mesh)
        bpy.context.scene.collection.objects.link(body)
        body.parent = rig
        for name, vertices in (('root', [0, 1]), ('spine', [2, 3])):
            body.vertex_groups.new(name=name).add(vertices, 1.0, 'REPLACE')
        body.modifiers.new('Armature', 'ARMATURE').object = rig
        bpy.ops.wm.save_as_mainfile(filepath=out)
        """;

    private static readonly string[] s_deformBones = ["root", "spine"];
    private static readonly string[] s_everyBone = ["ik_target", "pole", "root", "spine"];

    [Test]
    public async Task the_bone_choice_is_stamped_and_a_glb_made_the_other_way_is_stale()
    {
        var full = BlenderModelConverter.Stamp(new GlbTestBuilder().Build(), s_stamp);
        var deformOnly = BlenderModelConverter.Stamp(new GlbTestBuilder().Build(), s_stamp with { DeformBonesOnly = true });

        await Assert.That(BlenderModelConverter.IsCurrent(full, "abc123", null, _ => null)).IsTrue();
        await Assert.That(BlenderModelConverter.IsCurrent(full, "abc123", null, _ => null, deformBonesOnly: true)).IsFalse();
        await Assert.That(BlenderModelConverter.IsCurrent(deformOnly, "abc123", null, _ => null, deformBonesOnly: true)).IsTrue();
        await Assert.That(BlenderModelConverter.IsCurrent(deformOnly, "abc123", null, _ => null)).IsFalse();
        // A full skeleton stamps nothing, so a GLB from before the option still reads as one.
        await Assert.That(Extras(full).ContainsKey(BlenderModelConverter.DeformBonesOnlyExtra)).IsFalse();
        await Assert.That(Extras(deformOnly)[BlenderModelConverter.DeformBonesOnlyExtra]!.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task a_stored_conversion_is_stamped_with_the_bones_it_was_made_with_not_the_project_default()
    {
        var root = Path.Combine(Path.GetTempPath(), $"paradise_deform_store_{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "assets", "models"));
        try
        {
            File.WriteAllText(Path.Combine(root, "assets", "project.toml"), "name = \"game\"\nschema_version = 1\n");
            File.WriteAllBytes(Path.Combine(root, "assets", "models", "rig.blend"), [1, 2, 3]);
            var fileSystem = new PhysicalFileSystem();
            var blend = new AssetProjectLayout(fileSystem.ConvertPathFromInternal(root)).Assets / "models/rig.blend";
            var export = new BlenderModelConverter.Export([new(null, new GlbTestBuilder().Build())], [], null, DeformBonesOnly: true);

            ModelSource.Store(fileSystem, blend, export, "Blender 4.4.0");

            var stored = File.ReadAllBytes(Path.Combine(root, ".editor", "converted", "models", "rig.blend.glb"));
            await Assert.That(Extras(stored)[BlenderModelConverter.DeformBonesOnlyExtra]?.GetValue<bool>()).IsTrue();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Test]
    public async Task deform_bones_only_prunes_control_bones_from_the_skin_and_every_bone_keeps_them()
    {
        using var rig = Rig();
        if (rig.Blender is null) return;

        var deformOnly = BlenderModelConverter.Convert(rig.Blender, rig.Blend, deformBonesOnly: true);
        var everyBone = BlenderModelConverter.Convert(rig.Blender, rig.Blend);

        await Assert.That(deformOnly.Failure).IsNull();
        await Assert.That(everyBone.Failure).IsNull();
        await Assert.That(deformOnly.DeformBonesOnly).IsTrue();
        await Assert.That(everyBone.DeformBonesOnly).IsFalse();
        await Assert.That(SkinJoints(deformOnly.Models!.Single().Glb)).IsEquivalentTo(s_deformBones);
        await Assert.That(SkinJoints(everyBone.Models!.Single().Glb)).IsEquivalentTo(s_everyBone);
    }

    [Test]
    public async Task every_read_follows_the_project_default_and_flipping_it_converts_again()
    {
        using var rig = Rig();
        if (rig.Blender is null) return;
        var fileSystem = new PhysicalFileSystem();
        var layout = new AssetProjectLayout(fileSystem.ConvertPathFromInternal(rig.Root));
        var blend = layout.Assets / "models/rig.blend";

        SetDefault(rig, deformBonesOnly: true);
        var byDefault = ModelSource.ReadGlb(fileSystem, blend);
        SetDefault(rig, deformBonesOnly: false);
        var flipped = ModelSource.ReadGlb(fileSystem, blend);
        var overridden = ModelSource.ReadGlb(fileSystem, blend, deformBonesOnly: true);
        var reused = ModelSource.ReadGlb(fileSystem, blend, deformBonesOnly: true);

        await Assert.That(SkinJoints(byDefault)).IsEquivalentTo(s_deformBones);
        await Assert.That(SkinJoints(flipped)).IsEquivalentTo(s_everyBone);
        await Assert.That(SkinJoints(overridden)).IsEquivalentTo(s_deformBones);
        await Assert.That(reused).IsEquivalentTo(overridden);
        await Assert.That(File.ReadAllBytes(Path.Combine(rig.Root, ".editor", "converted", "models", "rig.blend.glb"))).IsEquivalentTo(overridden);
    }

    private static JsonObject Extras(byte[] glb)
    {
        GlbBinary.TryRead(glb, out var gltf, out _);
        return (JsonObject)gltf["asset"]!["extras"]!;
    }

    /// <summary>The names of the first skin's joints, sorted.</summary>
    private static string[] SkinJoints(byte[] glb)
    {
        if (!GlbBinary.TryRead(glb, out var gltf, out _)) throw new InvalidDataException("not a GLB");
        var nodes = (JsonArray)gltf["nodes"]!;
        var joints = (JsonArray)gltf["skins"]![0]!["joints"]!;
        return [.. joints.Select(joint => (string)nodes[(int)joint!]!["name"]!).Order(StringComparer.Ordinal)];
    }

    private static void SetDefault(TemporaryRig rig, bool deformBonesOnly) =>
        File.WriteAllText(Path.Combine(rig.Root, "assets", "project.toml"),
            $"name = \"game\"\nschema_version = 1\n\n[convert]\ndeform_bones_only = {(deformBonesOnly ? "true" : "false")}\n");

    /// <summary>A project holding <c>assets/models/rig.blend</c>, built by the installed Blender, or none (the test skips) without one.</summary>
    private static TemporaryRig Rig()
    {
        var blender = BlenderModelConverter.FindBlender();
        if (blender is null)
        {
            Skip.Test("needs Blender");
            return new TemporaryRig(null, "", "");
        }

        var root = Path.Combine(Path.GetTempPath(), $"paradise_deform_bones_{Guid.NewGuid():N}");
        var models = Path.Combine(root, "assets", "models");
        Directory.CreateDirectory(models);
        File.WriteAllText(Path.Combine(root, "assets", "project.toml"), "name = \"game\"\nschema_version = 1\n");
        var script = Path.Combine(root, "build.py");
        var blend = Path.Combine(models, "rig.blend");
        File.WriteAllText(script, BuildScript);
        var run = ProcessTools.Run(blender, string.Join(' ', [
            "--background", "--factory-startup", "--python-exit-code", "1",
            "--python", ProcessTools.QuoteArgument(script), "--", ProcessTools.QuoteArgument(blend),
        ]), timeoutMilliseconds: 120_000);
        if (!run.Succeeded) throw new InvalidOperationException(run.Describe("Blender building rig.blend", 120_000));
        return new TemporaryRig(blender, root, blend);
    }

    private sealed record TemporaryRig(string? Blender, string Root, string Blend) : IDisposable
    {
        public void Dispose()
        {
            if (Blender is not null) Directory.Delete(Root, recursive: true);
        }
    }
}
