using System.Numerics;

using Microsoft.Extensions.Logging;

using Paradise.Animation;
using Paradise.Assets.Documents;
using Paradise.Assets.Gltf;
using Paradise.Assets.Gltf.Test;
using Paradise.Assets.Mesh;
using Paradise.Assets.Project;
using Paradise.Authoring;

using Zio;
using Zio.FileSystems;

namespace Paradise.Assets.Pipeline.Test;

/// <summary>
/// An avatar: one skeleton that skinned meshes and clips of other model files bind to by joint name
/// (#247). Two characters exported from one rig in different node orders, and an animation pack with
/// a joint fewer and a prop more, cook to one skeleton; any clip poses either mesh as the glTF
/// reference poses its own file; a missing skin joint or a moved parent fails the build; and a
/// document that names no other model's skeleton cooks the bytes it always did.
/// </summary>
public class SharedSkeletonTests
{
    /// <summary>What ozz's 16-bit keys cost on a metre-scale rig, as in <see cref="AnimationGoldenTests"/>.</summary>
    private const float Tolerance = 1e-3f;

    private const string SkeletonPath = "models/avatar.skeleton";

    private static readonly AssetProjectLayout s_layout = new("/game");

    private static readonly float[] s_ratios = [0f, 0.1f, 0.3f, 0.5f, 0.55f, 0.7f, 0.9f, 1f];

    private sealed record Rest(string? Parent, Vector3 Translation, Quaternion Rotation);

    /// <summary>The rig every file shares, by joint name; each file lists its nodes in its own order.</summary>
    private static readonly Dictionary<string, Rest> s_rig = new(StringComparer.Ordinal)
    {
        ["Armature"] = new(null, Vector3.Zero, Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.5f)),
        ["hips"] = new("Armature", new Vector3(0f, 1f, 0f), Quaternion.Identity),
        ["spine"] = new("hips", new Vector3(0f, 0.3f, 0f), Quaternion.Identity),
        ["head"] = new("spine", new Vector3(0f, 0.4f, 0f), Quaternion.Identity),
        ["thigh"] = new("hips", new Vector3(0.1f, -0.1f, 0f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.1f)),
        ["shin"] = new("thigh", new Vector3(0f, -0.45f, 0f), Quaternion.Identity),
        ["tail"] = new("hips", new Vector3(0f, 0f, -0.2f), Quaternion.Identity),
        ["Prop"] = new(null, new Vector3(0.5f, 0f, 0f), Quaternion.Identity),
    };

    private static readonly string[] s_avatarNodes = ["Body", "Armature", "hips", "spine", "head", "thigh", "shin"];
    private static readonly string[] s_avatarSkin = ["hips", "spine", "head", "thigh", "shin"];
    private static readonly string[] s_outfitNodes = ["shin", "thigh", "head", "spine", "hips", "Armature", "Outfit"];
    private static readonly string[] s_outfitSkin = ["shin", "hips", "thigh"];
    private static readonly string[] s_packNodes = ["Armature", "hips", "thigh", "shin", "spine", "Prop"];

    private enum Animation
    {
        None,
        Idle,
        Run,
    }

    private static byte[] AvatarGlb() => Model(s_avatarNodes, "Body", s_avatarSkin, Animation.Idle);

    private static byte[] OutfitGlb(params (string Joint, string? Parent)[] reparent) => Model(s_outfitNodes, "Outfit", s_outfitSkin, Animation.None, reparent);

    private static byte[] PackGlb(params (string Joint, string? Parent)[] reparent) => Model(s_packNodes, null, null, Animation.Run, reparent);

    /// <summary>A file of the shared rig: <paramref name="nodes"/> in glTF order, a triangle on <paramref name="meshNode"/> skinned to <paramref name="skin"/> with rest-pose inverse binds, and the named clip.</summary>
    private static byte[] Model(string[] nodes, string? meshNode, string[]? skin, Animation animation, params (string Joint, string? Parent)[] reparent)
    {
        var parents = nodes.ToDictionary(name => name, name => name == meshNode ? null : s_rig[name].Parent, StringComparer.Ordinal);
        foreach (var (joint, parent) in reparent) parents[joint] = parent;
        var at = nodes.Select((name, index) => (name, index)).ToDictionary(pair => pair.name, pair => pair.index, StringComparer.Ordinal);

        var b = new GlbTestBuilder();
        int? mesh = null;
        if (skin is not null)
        {
            var position = b.AddFloatAccessor([0f, 1f, 0f, 0.1f, 0.5f, 0f, 0f, 1.6f, 0f], "VEC3");
            var jointsView = b.AddBufferView(new byte[] { 0, 0, 0, 0, (byte)(1 % skin.Length), 0, 0, 0, (byte)(2 % skin.Length), 0, 0, 0 });
            var joints = b.AddAccessor(jointsView, GlbTestBuilder.UByte, "VEC4", 3);
            var weights = b.AddFloatAccessor([1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f], "VEC4");
            mesh = b.AddMesh(GlbTestBuilder.Primitive(position, joints: joints, weights: weights));
        }

        foreach (var name in nodes)
        {
            if (name == meshNode)
            {
                b.AddNode(mesh: mesh, skin: 0, name: name);
                continue;
            }

            int[] children = [.. nodes.Where(child => parents[child] == name).Select(child => at[child])];
            var rest = s_rig[name];
            b.AddNode(
                translation: [rest.Translation.X, rest.Translation.Y, rest.Translation.Z],
                rotation: Floats(rest.Rotation),
                children: children.Length == 0 ? null : children,
                name: name);
        }

        if (skin is not null)
        {
            var binds = skin.SelectMany(joint => Floats(Inverse(World(joint, parents)))).ToArray();
            b.AddSkin([.. skin.Select(joint => at[joint])], b.AddFloatAccessor(binds, "MAT4"), name: "rig");
        }

        switch (animation)
        {
            case Animation.Idle:
                var two = b.AddFloatAccessor([0f, 1f], "SCALAR");
                b.AddAnimation("idle", (at["spine"], "rotation", two, b.AddFloatAccessor([.. Floats(Quaternion.Identity), .. Floats(Turn(Vector3.UnitX, 0.4f))], "VEC4"), null));
                break;

            case Animation.Run:
                var three = b.AddFloatAccessor([0f, 0.5f, 1f], "SCALAR");
                var channels = new List<(int, string, int, int, string?)>
                {
                    (at["hips"], "translation", three, b.AddFloatAccessor([0f, 1f, 0f, 0f, 1.1f, 0.2f, 0f, 1f, 0.4f], "VEC3"), null),
                    (at["spine"], "rotation", three, Rotations(b, Quaternion.Identity, Turn(Vector3.UnitX, 0.3f), Turn(Vector3.UnitX, 0.6f)), null),
                    (at["thigh"], "rotation", three, Rotations(b, Turn(Vector3.UnitZ, 0.1f), Turn(Vector3.UnitX, 0.6f), Turn(Vector3.UnitZ, 0.1f)), null),
                    (at["shin"], "rotation", three, Rotations(b, Quaternion.Identity, Turn(Vector3.UnitX, 0.8f), Quaternion.Identity), null),
                };
                if (at.TryGetValue("Prop", out var prop))
                {
                    channels.Add((prop, "translation", three, b.AddFloatAccessor([0.5f, 0f, 0f, 0.5f, 0.5f, 0f, 0.5f, 1f, 0f], "VEC3"), null));
                }

                b.AddAnimation("run", [.. channels]);
                break;
        }

        b.SetSceneRoots([.. nodes.Where(name => parents[name] is null).Select(name => at[name])]);
        return b.Build();
    }

    private static Quaternion Turn(Vector3 axis, float angle) => Quaternion.CreateFromAxisAngle(axis, angle);

    private static int Rotations(GlbTestBuilder b, params Quaternion[] keys) => b.AddFloatAccessor([.. keys.SelectMany(Floats)], "VEC4");

    private static float[] Floats(Quaternion q) => [q.X, q.Y, q.Z, q.W];

    /// <summary>glTF's column-major order is the row-vector matrix read row by row.</summary>
    private static float[] Floats(Matrix4x4 m) => [m.M11, m.M12, m.M13, m.M14, m.M21, m.M22, m.M23, m.M24, m.M31, m.M32, m.M33, m.M34, m.M41, m.M42, m.M43, m.M44];

    private static Matrix4x4 Local(string joint) => Matrix4x4.CreateFromQuaternion(s_rig[joint].Rotation) * Matrix4x4.CreateTranslation(s_rig[joint].Translation);

    private static Matrix4x4 World(string joint, IReadOnlyDictionary<string, string?> parents)
        => parents[joint] is { } parent ? Local(joint) * World(parent, parents) : Local(joint);

    private static Matrix4x4 Inverse(Matrix4x4 m) => Matrix4x4.Invert(m, out var inverse) ? inverse : throw new InvalidOperationException("singular rest pose");

    private sealed record Rig(MemoryFileSystem FileSystem, AssetReference Avatar, AssetReference Outfit, AssetReference Pack, AssetReference Skeleton);

    /// <summary>The avatar's own skeleton and skinned mesh, the outfit's skinned mesh and the pack's clip, both bound to the avatar's skeleton.</summary>
    private static Rig Project(byte[]? outfit = null, byte[]? pack = null)
    {
        var fileSystem = ProjectVerifierTests.CreateProject();
        var avatar = Source(fileSystem, "models/avatar.glb", AvatarGlb());
        var outfitSource = Source(fileSystem, "models/outfit.glb", outfit ?? OutfitGlb());
        var packSource = Source(fileSystem, "models/pack.glb", pack ?? PackGlb());
        var skeleton = Document(fileSystem, SkeletonPath, new MeshReferenceDocument(avatar, MeshSlot.Skeleton));
        Document(fileSystem, "models/avatar.skinnedmesh", new MeshReferenceDocument(avatar, MeshSlot.SkinnedMesh, Skeleton: skeleton));
        Document(fileSystem, "models/outfit.skinnedmesh", new MeshReferenceDocument(outfitSource, MeshSlot.SkinnedMesh, Skeleton: skeleton));
        Document(fileSystem, "models/pack.run.anim", new MeshReferenceDocument(packSource, MeshSlot.Clip, "run", 0, Skeleton: skeleton));
        return new Rig(fileSystem, avatar, outfitSource, packSource, skeleton);
    }

    private static AssetReference Source(MemoryFileSystem fileSystem, string path, byte[] glb)
    {
        fileSystem.WriteAllBytes("/game/assets/" + path, glb);
        return new AssetReference(ProjectVerifierTests.Mint(fileSystem, "/game/assets/" + path), path);
    }

    private static AssetReference Document(MemoryFileSystem fileSystem, string path, MeshReferenceDocument document)
    {
        fileSystem.WriteAllBytes("/game/assets/" + path, document.WriteBytes());
        return new AssetReference(ProjectVerifierTests.Mint(fileSystem, "/game/assets/" + path), path);
    }

    private static BuildResult Build(MemoryFileSystem fileSystem, ILogger? logger = null)
        => new BuildRunner(fileSystem, s_layout, new BuildRunnerTests.FakeEncoder(), logger).Run();

    private static string[] JointNames(byte[] skeletonArchive)
    {
        using var skeleton = OzzArchive.ReadSkeleton(skeletonArchive);
        ref var joints = ref skeleton.Value;
        var names = new string[joints.JointCount];
        for (var joint = 0; joint < names.Length; joint++) names[joint] = joints.Names[joint].ToString();
        return names;
    }

    /// <summary>The model matrices <paramref name="animationArchive"/> poses <paramref name="skeletonArchive"/> to at <paramref name="ratio"/>, as the runtime samples them.</summary>
    private static Matrix4x4[] Pose(byte[] skeletonArchive, byte[] animationArchive, float ratio)
    {
        using var skeletonBlob = OzzArchive.ReadSkeleton(skeletonArchive);
        using var animationBlob = OzzArchive.ReadAnimation(animationArchive);
        ref var skeleton = ref skeletonBlob.Value;
        ref var animation = ref animationBlob.Value;
        using var contextBlob = SamplingContext.Create(animation.TrackCount);
        ref var context = ref contextBlob.Value;
        using var locals = JointPoses.Create(animation.TrackCount);
        var models = new Matrix4x4[skeleton.JointCount];
        context.Sample(ref animation, ratio, ref locals.Value);
        LocalToModel.Compute(ref skeleton, ref locals.Value, models);
        return models;
    }

    private static int NodeOf(GltfAsset asset, string name) => Array.FindIndex(asset.Nodes, node => node.Name == name);

    /// <summary>The joint's world matrix by the glTF reference on the pack's own file; a joint the pack lacks holds its rest pose under its parent.</summary>
    private static Matrix4x4 ReferenceWorld(GltfAnimationRig rig, GltfAsset pack, string joint)
    {
        var node = NodeOf(pack, joint);
        if (node >= 0) return rig.WorldMatrix(node);
        return s_rig[joint].Parent is { } parent ? Local(joint) * ReferenceWorld(rig, pack, parent) : Local(joint);
    }

    private static float MaxAbs(Matrix4x4 m)
    {
        var max = 0f;
        foreach (var v in Floats(m)) max = MathF.Max(max, MathF.Abs(v));
        return max;
    }

    /// <summary>The worst model-matrix error over the clip, against the reference on the pack's own file, for every joint the pack has.</summary>
    private static float WorstJointError(byte[] skeletonArchive, byte[] animationArchive, GltfAsset pack)
    {
        var names = JointNames(skeletonArchive);
        var rig = new GltfAnimationRig(pack);
        var clip = pack.Animations[0];
        var worst = 0f;
        foreach (var ratio in s_ratios)
        {
            rig.EvaluatePose(clip, ratio * clip.Duration);
            var models = Pose(skeletonArchive, animationArchive, ratio);
            for (var joint = 0; joint < names.Length; joint++)
            {
                if (NodeOf(pack, names[joint]) is var node and >= 0) worst = MathF.Max(worst, MaxAbs(models[joint] - rig.WorldMatrix(node)));
            }
        }

        return worst;
    }

    [Test]
    public async Task a_clip_cooked_against_a_shared_skeleton_samples_to_the_reference_on_its_own_glb()
    {
        var avatar = GltfCook.Cook(GltfSceneReader.ReadGeometry(AvatarGlb()));
        var packAsset = GltfSceneReader.ReadGeometry(PackGlb());
        var pack = GltfCook.Cook(packAsset);
        var problems = new List<string>();

        var bound = SkeletonBinding.Clip(pack.Clips[0], AnimationBlob.NoRootMotion, pack, avatar.Skeleton!, SkeletonPath, problems, out _, out var note);

        await Assert.That(problems).IsEmpty();
        var archive = GltfCook.BuildClip(bound!, avatar.Skeleton!);
        await Assert.That(WorstJointError(avatar.Skeleton!, archive, packAsset)).IsLessThan(Tolerance);

        // The pack has no head: it holds its rest pose under the animated spine.
        var names = JointNames(avatar.Skeleton!);
        var head = Array.IndexOf(names, "head");
        var spine = Array.IndexOf(names, "spine");
        var resting = 0f;
        foreach (var ratio in s_ratios)
        {
            var models = Pose(avatar.Skeleton!, archive, ratio);
            resting = MathF.Max(resting, MaxAbs(models[head] - Local("head") * models[spine]));
        }

        await Assert.That(resting).IsLessThan(Tolerance);
        await Assert.That(note).IsNotNull();
        await Assert.That(note!).Contains("'head'");
        await Assert.That(note).Contains("'Prop'");

        // What the cook did before: the pack's own joint indices over the shared skeleton pose the wrong joints.
        await Assert.That(WorstJointError(avatar.Skeleton!, GltfCook.BuildClip(pack.Clips[0], avatar.Skeleton!), packAsset)).IsGreaterThan(Tolerance);
    }

    [Test]
    public async Task two_meshes_and_a_pack_cook_to_one_skeleton_and_the_clip_poses_either_mesh()
    {
        var rig = Project();
        using var fileSystem = rig.FileSystem;

        var result = Build(fileSystem);

        await Assert.That(result.Errors).IsEmpty();
        await Assert.That(fileSystem.EnumerateFiles("/game/build", "*.skeleton", SearchOption.AllDirectories).Count()).IsEqualTo(1);
        var skeleton = fileSystem.ReadAllBytes("/game/build/" + SkeletonPath);
        var run = fileSystem.ReadAllBytes("/game/build/models/pack.run.anim");
        var names = JointNames(skeleton);
        var packAsset = GltfSceneReader.ReadGeometry(PackGlb());
        var reference = new GltfAnimationRig(packAsset);

        var outfit = MeshBlobFormat.Read(fileSystem.ReadAllBytes("/game/build/models/outfit.skinnedmesh"));
        await Assert.That(outfit.Skin!.Skeleton).IsEqualTo(SkeletonPath);
        await Assert.That(outfit.Skin.Joints.Select(joint => names[joint])).IsEquivalentTo(s_outfitSkin, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(outfit.Draws[0].NodeIndex).IsEqualTo(-1);

        foreach (var mesh in new[] { "avatar", "outfit" })
        {
            var skin = MeshBlobFormat.Read(fileSystem.ReadAllBytes($"/game/build/models/{mesh}.skinnedmesh")).Skin!;
            var palette = new Matrix4x4[skin.Joints.Length];
            var worst = 0f;
            foreach (var ratio in s_ratios)
            {
                reference.EvaluatePose(packAsset.Animations[0], ratio * packAsset.Animations[0].Duration);
                SkinningPalette.Compute(Pose(skeleton, run, ratio), skin.Joints, skin.InverseBindMatrices, -1, palette);
                for (var slot = 0; slot < palette.Length; slot++)
                {
                    var expected = skin.InverseBindMatrices[slot] * ReferenceWorld(reference, packAsset, names[skin.Joints[slot]]);
                    worst = MathF.Max(worst, MaxAbs(palette[slot] - expected));
                }
            }

            await Assert.That(worst).IsLessThan(Tolerance).Because(mesh);
        }

        await Assert.That(ProjectVerifier.Verify(fileSystem, s_layout).Where(finding => finding.Severity == VerifySeverity.Error)).IsEmpty();
    }

    [Test]
    public async Task naming_no_other_models_skeleton_cooks_the_per_model_bytes()
    {
        using var fileSystem = ProjectVerifierTests.CreateProject();
        var glb = AvatarGlb();
        var avatar = Source(fileSystem, "models/avatar.glb", glb);
        var skeleton = Document(fileSystem, SkeletonPath, new MeshReferenceDocument(avatar, MeshSlot.Skeleton));
        Document(fileSystem, "models/avatar.skinnedmesh", new MeshReferenceDocument(avatar, MeshSlot.SkinnedMesh, Skeleton: skeleton));
        Document(fileSystem, "models/avatar.idle.anim", new MeshReferenceDocument(avatar, MeshSlot.Clip, "idle", 0));
        Document(fileSystem, "models/avatar.own.anim", new MeshReferenceDocument(avatar, MeshSlot.Clip, "idle", 0, Skeleton: skeleton));

        var result = Build(fileSystem);

        await Assert.That(result.Errors).IsEmpty();
        var cooked = GltfCook.Cook(GltfSceneReader.ReadGeometry(glb));
        var clip = GltfCook.BuildClip(cooked.Clips[0], cooked.Skeleton!);
        var mesh = MeshBlobFormat.Write(cooked.Mesh with { Skin = cooked.Mesh.Skin! with { Skeleton = SkeletonPath } });
        await Assert.That(fileSystem.ReadAllBytes("/game/build/" + SkeletonPath)).IsEquivalentTo(cooked.Skeleton!, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(fileSystem.ReadAllBytes("/game/build/models/avatar.skinnedmesh")).IsEquivalentTo(mesh, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(fileSystem.ReadAllBytes("/game/build/models/avatar.idle.anim")).IsEquivalentTo(clip, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(fileSystem.ReadAllBytes("/game/build/models/avatar.own.anim")).IsEquivalentTo(clip, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task a_skin_joint_the_skeleton_lacks_fails_the_build_and_verify_naming_it()
    {
        var rig = Project(outfit: Model([.. s_outfitNodes, "tail"], "Outfit", [.. s_outfitSkin, "tail"], Animation.None));
        using var fileSystem = rig.FileSystem;

        var result = Build(fileSystem);

        await Assert.That(result.Succeeded).IsFalse();
        var error = result.Errors.First(message => message.Contains("'tail'", StringComparison.Ordinal));
        await Assert.That(error).Contains("models/outfit.skinnedmesh");
        await Assert.That(error).Contains(SkeletonPath);

        var finding = ProjectVerifier.Verify(fileSystem, s_layout).Single(finding => finding.Severity == VerifySeverity.Error);
        await Assert.That(finding.Path.GetName()).IsEqualTo("outfit.skinnedmesh");
        await Assert.That(finding.Message).Contains("skin joint 'tail' is not a joint of skeleton");
    }

    [Test]
    public async Task a_matched_joint_with_another_parent_fails_the_build()
    {
        var mesh = Project(outfit: OutfitGlb(("shin", "hips")));
        using (mesh.FileSystem)
        {
            var result = Build(mesh.FileSystem);

            await Assert.That(result.Succeeded).IsFalse();
            await Assert.That(result.Errors.Any(message => message.Contains("models/outfit.skinnedmesh", StringComparison.Ordinal)
                && message.Contains("joint 'shin' has parent 'hips' in the model but 'thigh'", StringComparison.Ordinal))).IsTrue();
        }

        var clip = Project(pack: PackGlb(("spine", "Armature")));
        using (clip.FileSystem)
        {
            var result = Build(clip.FileSystem);

            await Assert.That(result.Succeeded).IsFalse();
            await Assert.That(result.Errors.Any(message => message.Contains("models/pack.run.anim", StringComparison.Ordinal)
                && message.Contains("joint 'spine' has parent 'Armature' in the model but 'hips'", StringComparison.Ordinal))).IsTrue();
        }
    }

    [Test]
    public async Task an_ancestor_whose_name_repeats_in_the_skeleton_is_an_error_not_a_skipped_check()
    {
        // Every skin joint's parent matches by name, but the skeleton has two Armatures and hips
        // sits under the one below Prop: comparing names cannot place it, so it must not bind.
        var outfit = GltfCook.Cook(GltfSceneReader.ReadGeometry(OutfitGlb()));
        string[] names = ["Prop", "Armature", "hips", "thigh", "shin", "Armature"];
        using var tree = SkeletonBlob.Create(names, [SkeletonBlob.NoParent, 0, 1, 2, 3, SkeletonBlob.NoParent], [.. names.Select(_ => JointPose.Identity)]);
        var problems = new List<string>();

        var bound = SkeletonBinding.Mesh(outfit.Mesh, outfit, OzzArchive.WriteSkeleton(ref tree.Value), SkeletonPath, problems);

        await Assert.That(bound).IsNull();
        await Assert.That(problems.Single()).Contains("ancestor joint 'Armature' occurs 1 time(s) in the model and 2");
    }

    [Test]
    public async Task an_unkeyed_root_motion_joint_has_its_parent_checked()
    {
        var avatar = GltfCook.Cook(GltfSceneReader.ReadGeometry(AvatarGlb()));
        var pack = GltfCook.Cook(GltfSceneReader.ReadGeometry(Model([.. s_packNodes, "head"], null, null, Animation.Run, ("head", "hips"))));
        var root = GltfCook.RootMotionJoint(pack, "head", out _);
        var problems = new List<string>();

        var bound = SkeletonBinding.Clip(pack.Clips[0], root, pack, avatar.Skeleton!, SkeletonPath, problems, out _, out _);

        await Assert.That(bound).IsNull();
        await Assert.That(problems.Single()).Contains("joint 'head' has parent 'hips' in the model but 'spine'");
    }

    [Test]
    public async Task a_clip_missing_skeleton_joints_cooks_with_a_warning_naming_them()
    {
        var rig = Project();
        using var fileSystem = rig.FileSystem;
        var log = new RecordingLogger();

        var result = Build(fileSystem, log);

        await Assert.That(result.Errors).IsEmpty();
        var warning = log.Warnings.Single(message => message.Contains("pack.run.anim", StringComparison.Ordinal));
        await Assert.That(warning).Contains("'head'");
        await Assert.That(warning).Contains("'Prop'");

        var finding = ProjectVerifier.Verify(fileSystem, s_layout).Single(finding => finding.Severity == VerifySeverity.Warning && finding.Path.GetName() == "pack.run.anim");
        await Assert.That(finding.Message).Contains("rest pose");
        await Assert.That(finding.Message).Contains("'head'");
    }

    [Test]
    public async Task root_motion_follows_its_joint_into_the_shared_skeleton()
    {
        var rig = Project();
        using var fileSystem = rig.FileSystem;
        const string meta = "/game/assets/models/pack.glb.meta";
        fileSystem.WriteAllText(meta, fileSystem.ReadAllText(meta) + "\n[glb]\nclips = [ { index = 0, name = \"run\", root_motion = true, root_bone = \"hips\" } ]\n");

        var result = Build(fileSystem);

        await Assert.That(result.Errors).IsEmpty();
        using var clip = OzzArchive.ReadAnimation(fileSystem.ReadAllBytes("/game/build/models/pack.run.anim"));
        var shared = Array.IndexOf(JointNames(fileSystem.ReadAllBytes("/game/build/" + SkeletonPath)), "hips");
        var own = Array.IndexOf(JointNames(GltfCook.Cook(GltfSceneReader.ReadGeometry(PackGlb())).Skeleton!), "hips");
        await Assert.That(clip.Value.RootMotionJoint).IsEqualTo(shared);
        await Assert.That(shared).IsNotEqualTo(own);
    }

    [Test]
    public async Task verify_and_the_build_refuse_a_dangling_or_wrong_kind_skeleton()
    {
        var rig = Project();
        using var fileSystem = rig.FileSystem;
        var mesh = new AssetReference(SidecarMeta.Load(fileSystem, "/game/assets/models/avatar.skinnedmesh.meta").Guid, "models/avatar.skinnedmesh");
        Document(fileSystem, "models/pack.wrong.anim", new MeshReferenceDocument(rig.Pack, MeshSlot.Clip, "run", 0, Skeleton: mesh));
        Document(fileSystem, "models/pack.gone.anim", new MeshReferenceDocument(rig.Pack, MeshSlot.Clip, "run", 0, Skeleton: new AssetReference(Guid.NewGuid(), "rigs/gone.skeleton")));

        var errors = ProjectVerifier.Verify(fileSystem, s_layout).Where(finding => finding.Severity == VerifySeverity.Error).ToList();

        var wrong = errors.Single(finding => finding.Path.GetName() == "pack.wrong.anim");
        await Assert.That(wrong.Message).Contains("not a .skeleton document");
        var gone = errors.Single(finding => finding.Path.GetName() == "pack.gone.anim");
        await Assert.That(gone.Message).Contains("rigs/gone.skeleton");
        await Assert.That(errors.Count).IsEqualTo(2);

        var result = Build(fileSystem);
        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Errors.Any(message => message.Contains("pack.wrong.anim", StringComparison.Ordinal) && message.Contains("not a .skeleton document", StringComparison.Ordinal))).IsTrue();
    }

    [Test]
    public async Task the_reference_graph_follows_a_clips_skeleton()
    {
        var rig = Project();
        using var fileSystem = rig.FileSystem;

        var moved = AssetMover.Move(fileSystem, s_layout, "/game/assets/" + SkeletonPath, "/game/assets/rigs/human.skeleton");

        await Assert.That(moved.Errors).IsEmpty();
        await Assert.That(MeshReferenceDocument.Load(fileSystem, "/game/assets/models/pack.run.anim").Skeleton!.Path).IsEqualTo("rigs/human.skeleton");
        await Assert.That(MeshReferenceDocument.Load(fileSystem, "/game/assets/models/outfit.skinnedmesh").Skeleton!.Path).IsEqualTo("rigs/human.skeleton");
        await Assert.That(Build(fileSystem).Errors).IsEmpty();
        using var clip = OzzArchive.ReadAnimation(fileSystem.ReadAllBytes("/game/build/models/pack.run.anim"));
        await Assert.That(clip.Value.TrackCount).IsEqualTo(s_avatarNodes.Length);
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly List<string> _warnings = [];

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_warnings) return [.. _warnings];
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Warning) return;
            lock (_warnings) _warnings.Add(formatter(state, exception));
        }
    }
}
