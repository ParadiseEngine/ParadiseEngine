using TUnit.Assertions.Enums;
using System.Numerics;

using Paradise.Animation;
using Paradise.Assets.Gltf;
using Paradise.Assets.Gltf.Test;
using Paradise.Assets.Mesh;

namespace Paradise.Assets.Pipeline.Test;

/// <summary>
/// Pins deterministic model cooking: rigid draws bake node transforms into vertices, skinned
/// draws retain bind space, and scene-order draws preserve material slots.
/// </summary>
public class GltfCookTests
{
    [Test]
    public async Task a_rigid_mesh_bakes_its_node_transform_into_the_vertices()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position));
        var node = b.AddNode(mesh: mesh, translation: [10f, 0f, 0f], name: "Crate");
        b.SetSceneRoots(node);

        var cooked = GltfCook.Cook(GltfSceneReader.ReadGeometry(b.Build()));

        await Assert.That(cooked.Mesh.Layout).IsEqualTo(MeshVertexLayout.Static);
        await Assert.That(cooked.Mesh.VertexCount).IsEqualTo(3);
        await Assert.That(cooked.Mesh.Vertices[0]).IsEqualTo(10f);
        await Assert.That(cooked.Mesh.Vertices[MeshBlob.StaticFloatsPerVertex]).IsEqualTo(11f);
        await Assert.That(cooked.Mesh.BoundsMin).IsEqualTo(new Vector3(10, 0, 0));
        await Assert.That(cooked.Mesh.BoundsMax).IsEqualTo(new Vector3(11, 1, 0));
        await Assert.That(cooked.Mesh.Draws.Count).IsEqualTo(1);
        await Assert.That(cooked.Mesh.Draws[0]).IsEqualTo(new MeshDrawData(0, 3, 0, -1, -1, "Crate"));
        await Assert.That(cooked.Skeleton).IsNull();
        await Assert.That(cooked.Clips).IsEmpty();
    }

    /// <summary>The tangents the reader computes for a glTF without them reach the blob, with the vertices a mirrored texture splits.</summary>
    [Test]
    public async Task a_normal_mapped_mesh_without_tangents_cooks_with_computed_ones()
    {
        var b = new GlbTestBuilder();
        // Two quads facing +Y that share the edge at x = 0, where the texture is mirrored: U is |x|.
        var position = b.AddFloatAccessor([-1f, 0f, 0f, -1f, 0f, 1f, 0f, 0f, 0f, 0f, 0f, 1f, 1f, 0f, 0f, 1f, 0f, 1f], "VEC3");
        var normal = b.AddFloatAccessor([0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f, 0f], "VEC3");
        var uv = b.AddFloatAccessor([1f, 0f, 1f, 1f, 0f, 0f, 0f, 1f, 1f, 0f, 1f, 1f], "VEC2");
        var indices = b.AddIndexAccessor([0, 1, 3, 0, 3, 2, 2, 3, 5, 2, 5, 4]);
        var material = b.AddMaterial(new System.Text.Json.Nodes.JsonObject
        {
            ["normalTexture"] = new System.Text.Json.Nodes.JsonObject { ["index"] = b.AddTexture(b.AddImage([1, 2, 3, 4])) },
        });
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position, normal, uv, indices: indices, material: material));
        b.SetSceneRoots(b.AddNode(mesh: mesh, translation: [0f, 2f, 0f]));

        var cooked = GltfCook.Cook(GltfSceneReader.ReadGeometry(b.Build()));

        var stride = MeshBlob.StaticFloatsPerVertex;
        await Assert.That(cooked.Mesh.VertexCount).IsEqualTo(6 + 2);
        await Assert.That(cooked.Mesh.Indices).IsEquivalentTo(new uint[] { 0, 1, 3, 0, 3, 2, 6, 7, 5, 6, 5, 4 }, CollectionOrdering.Matching);
        await Assert.That(cooked.Mesh.Vertices.AsSpan(2 * stride + 8, 4).ToArray()).IsEquivalentTo(new float[] { -1, 0, 0, -1 }, CollectionOrdering.Matching);
        await Assert.That(cooked.Mesh.Vertices.AsSpan(6 * stride + 8, 4).ToArray()).IsEquivalentTo(new float[] { 1, 0, 0, 1 }, CollectionOrdering.Matching);
        // The copy is the shared edge's vertex again, where the node put it.
        await Assert.That(cooked.Mesh.Vertices.AsSpan(6 * stride, 8).SequenceEqual(cooked.Mesh.Vertices.AsSpan(2 * stride, 8))).IsTrue();
        await Assert.That(cooked.Mesh.Vertices[6 * stride + 1]).IsEqualTo(2f);
    }

    /// <summary>A mirrored node's triangle, once its transform is baked in, still faces where the author saw it: the runtime draws it, and the navmesh bake reads it as walkable.</summary>
    [Test]
    public async Task a_mirrored_node_keeps_its_triangles_facing_the_same_way()
    {
        var b = new GlbTestBuilder();
        // Counter-clockwise seen from +Y: the face points up.
        var position = b.AddFloatAccessor([0f, 0f, 0f, 0f, 0f, 1f, 1f, 0f, 0f], "VEC3");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position, indices: b.AddIndexAccessor([0, 1, 2])));
        var plain = b.AddNode(mesh: mesh, name: "Plain");
        var mirrored = b.AddNode(mesh: mesh, scale: [-1f, 1f, 1f], name: "Mirrored");
        b.SetSceneRoots(plain, mirrored);

        var cooked = GltfCook.Cook(GltfSceneReader.ReadGeometry(b.Build()));

        await Assert.That(FaceNormal(cooked.Mesh, 0).Y).IsGreaterThan(0f);
        await Assert.That(FaceNormal(cooked.Mesh, 1).Y).IsGreaterThan(0f);
    }

    private static Vector3 FaceNormal(MeshData mesh, int draw)
    {
        var first = (int)mesh.Draws[draw].FirstIndex;
        Vector3 Corner(int i)
        {
            var at = (int)mesh.Indices[first + i] * MeshBlob.StaticFloatsPerVertex;
            return new Vector3(mesh.Vertices[at], mesh.Vertices[at + 1], mesh.Vertices[at + 2]);
        }

        return Vector3.Cross(Corner(1) - Corner(0), Corner(2) - Corner(0));
    }

    [Test]
    public async Task a_zero_scale_axis_bakes_finite_normals_and_a_non_uniform_scale_keeps_them_on_the_surface()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        var normal = b.AddFloatAccessor([0f, 0f, 1f, 0f, 0f, 1f, 0f, 0f, 1f], "VEC3");
        var tangent = b.AddFloatAccessor([1f, 0f, 0f, 1f, 1f, 0f, 0f, 1f, 1f, 0f, 0f, 1f], "VEC4");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position, normal: normal, tangent: tangent));
        var flattened = b.AddNode(mesh: mesh, scale: [1f, 1f, 0f], name: "Flat");
        var squashed = b.AddNode(mesh: mesh, scale: [4f, 1f, 1f], name: "Squashed");
        b.SetSceneRoots(flattened, squashed);

        var cooked = GltfCook.Cook(GltfSceneReader.ReadGeometry(b.Build()));

        var stride = MeshBlob.StaticFloatsPerVertex;
        await Assert.That(cooked.Mesh.Vertices.All(float.IsFinite)).IsTrue();
        // Squashed along X: the surface still faces +Z, and the tangent along X is unit length again.
        var second = 3 * stride;
        await Assert.That(cooked.Mesh.Vertices[second + 5]).IsEqualTo(1f);
        await Assert.That(cooked.Mesh.Vertices[second + 8]).IsEqualTo(1f);
    }

    [Test]
    public async Task two_instances_become_two_draws_in_scene_order_with_rebased_indices()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position));
        var first = b.AddNode(mesh: mesh, name: "A");
        var second = b.AddNode(mesh: mesh, translation: [0f, 0f, 5f], name: "B");
        b.SetSceneRoots(first, second);

        var cooked = GltfCook.Cook(GltfSceneReader.ReadGeometry(b.Build()));

        await Assert.That(cooked.Mesh.Draws.Select(d => d.Name ?? "")).IsEquivalentTo(new[] { "A", "B" }, CollectionOrdering.Matching);
        await Assert.That(cooked.Mesh.Draws[1].FirstIndex).IsEqualTo(3u);
        await Assert.That(cooked.Mesh.Draws[1].MaterialSlot).IsEqualTo(1);
        await Assert.That(cooked.Mesh.Indices).IsEquivalentTo(new uint[] { 0, 1, 2, 3, 4, 5 }, CollectionOrdering.Matching);
        await Assert.That(cooked.SlotMaterials).IsEquivalentTo(new[] { -1, -1 }, CollectionOrdering.Matching);
    }

    [Test]
    public async Task a_skinned_mesh_stays_in_bind_space_and_names_its_skin_and_node()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        var jointsView = b.AddBufferView(new byte[] { 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0 });
        var joints = b.AddAccessor(jointsView, GlbTestBuilder.UByte, "VEC4", 3);
        var weights = b.AddFloatAccessor([0.75f, 0.25f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 0f, 0f, 0f], "VEC4");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position, joints: joints, weights: weights));
        var meshNode = b.AddNode(mesh: mesh, skin: 0, translation: [3f, 0f, 0f], name: "Body");
        var hip = b.AddNode(translation: [0f, 1f, 0f], name: "hip", children: [2]);
        var knee = b.AddNode(rotation: [0f, 0f, 0.7071068f, 0.7071068f], name: "knee");
        var ibm = b.AddFloatAccessor([.. Identity(), .. Identity()], "MAT4");
        b.AddSkin([hip, knee], ibm, name: "rig");
        var times = b.AddFloatAccessor([0f, 1f], "SCALAR");
        var values = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0.7071068f, 0.7071068f], "VEC4");
        b.AddAnimation("Walk", (knee, "rotation", times, values, null));
        b.SetSceneRoots(meshNode, hip);

        var cooked = GltfCook.Cook(GltfSceneReader.ReadGeometry(b.Build()));

        await Assert.That(cooked.Mesh.Layout).IsEqualTo(MeshVertexLayout.Skinned);
        await Assert.That(cooked.Mesh.FloatsPerVertex).IsEqualTo(MeshBlob.SkinnedFloatsPerVertex);
        // Bind space: the node's translation is NOT baked; the palette carries it per frame.
        await Assert.That(cooked.Mesh.Vertices[0]).IsEqualTo(0f);
        await Assert.That(cooked.Mesh.Vertices[12]).IsEqualTo(0f);      // joint 0
        await Assert.That(cooked.Mesh.Vertices[13]).IsEqualTo(1f);      // joint 1
        await Assert.That(cooked.Mesh.Vertices[16]).IsEqualTo(0.75f);   // weight 0
        await Assert.That(cooked.Mesh.Draws[0].SkinIndex).IsEqualTo(0);
        await Assert.That(cooked.Mesh.Draws[0].NodeIndex).IsEqualTo(0);
        await Assert.That(cooked.Mesh.Skin!.Joints).IsEquivalentTo(new[] { 1, 2 }, CollectionOrdering.Matching);
        await Assert.That(cooked.Mesh.Skin.InverseBindMatrices.Length).IsEqualTo(2);
        await Assert.That(cooked.Skeleton).IsNotNull();
        using var skeleton = OzzArchive.ReadSkeleton(cooked.Skeleton!);
        await Assert.That(skeleton.Value.JointCount).IsEqualTo(3);
        await Assert.That(Names(ref skeleton.Value)).IsEquivalentTo(new[] { "Body", "hip", "knee" }, CollectionOrdering.Matching);
        await Assert.That(skeleton.Value.Parents[2]).IsEqualTo((short)1);
        await Assert.That(skeleton.Value.RestPoses[1].Translation).IsEqualTo(new Vector3(0, 1, 0));
        await Assert.That(cooked.Clips.Count).IsEqualTo(1);
        await Assert.That(cooked.Clips[0].Name).IsEqualTo("Walk");
        await Assert.That(cooked.Clips[0].Channels[0].Joint).IsEqualTo(2);
        await Assert.That(cooked.Clips[0].Channels[0].Path).IsEqualTo(ChannelPath.Rotation);
        await Assert.That(cooked.Clips[0].Duration).IsEqualTo(1f);
    }

    [Test]
    public async Task joints_are_depth_first_whatever_order_the_glb_lists_its_nodes()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        var jointsView = b.AddBufferView(new byte[] { 0, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 0 });
        var joints = b.AddAccessor(jointsView, GlbTestBuilder.UByte, "VEC4", 3);
        var weights = b.AddFloatAccessor([0.75f, 0.25f, 0f, 0f, 1f, 0f, 0f, 0f, 0f, 0f, 0f, 0f], "VEC4");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position, joints: joints, weights: weights));
        var knee = b.AddNode(rotation: [0f, 0f, 0.7071068f, 0.7071068f], name: "knee");                 // node 0, a child
        var hip = b.AddNode(translation: [0f, 1f, 0f], name: "hip", children: [knee]);                  // node 1, its parent
        var meshNode = b.AddNode(mesh: mesh, skin: 0, name: "Body");                                   // node 2
        var ibm = b.AddFloatAccessor([.. Identity(), .. Identity()], "MAT4");
        b.AddSkin([hip, knee], ibm, name: "rig");
        var times = b.AddFloatAccessor([0f, 1f], "SCALAR");
        var values = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0.7071068f, 0.7071068f], "VEC4");
        b.AddAnimation("Walk", (knee, "rotation", times, values, null));
        b.SetSceneRoots(meshNode, hip);

        var cooked = GltfCook.Cook(GltfSceneReader.ReadGeometry(b.Build()));

        // Roots in node order, each followed by its subtree: hip, knee, Body.
        using var skeleton = OzzArchive.ReadSkeleton(cooked.Skeleton!);
        await Assert.That(Names(ref skeleton.Value)).IsEquivalentTo(new[] { "hip", "knee", "Body" }, CollectionOrdering.Matching);
        await Assert.That(skeleton.Value.Parents.ToArray()).IsEquivalentTo(new short[] { -1, 0, -1 }, CollectionOrdering.Matching);
        await Assert.That(cooked.Mesh.Skin!.Joints).IsEquivalentTo(new[] { 0, 1 }, CollectionOrdering.Matching);
        await Assert.That(cooked.Mesh.Draws[0].NodeIndex).IsEqualTo(2);
        await Assert.That(cooked.Clips[0].Channels[0].Joint).IsEqualTo(1);
        // The skeleton and clip cook to ozz archives that load back.
        await Assert.That(skeleton.Value.FindJoint("knee")).IsEqualTo(1);
        using var clip = OzzArchive.ReadAnimation(GltfCook.BuildClip(cooked.Clips[0], cooked.Skeleton!));
        await Assert.That(clip.Value.Name.ToString()).IsEqualTo("Walk");
    }

    private static string[] Names(ref SkeletonBlob skeleton)
    {
        var names = new string[skeleton.JointCount];
        for (var i = 0; i < names.Length; i++) names[i] = skeleton.Names[i].ToString();
        return names;
    }

    [Test]
    public async Task the_blobs_round_trip_and_the_same_glb_gives_the_same_bytes()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position));
        b.SetSceneRoots(b.AddNode(mesh: mesh, name: "Crate"));
        var glb = b.Build();

        var once = MeshBlobFormat.Write(GltfCook.Cook(GltfSceneReader.ReadGeometry(glb)).Mesh);
        var twice = MeshBlobFormat.Write(GltfCook.Cook(GltfSceneReader.ReadGeometry(glb)).Mesh);

        await Assert.That(once).IsEquivalentTo(twice, CollectionOrdering.Matching);
        await Assert.That(MeshBlobFormat.Read(once).Draws[0].Name).IsEqualTo("Crate");
    }

    [Test]
    public async Task two_skins_in_one_glb_are_refused_with_the_reason()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position));
        var node = b.AddNode(mesh: mesh);
        var ibm = b.AddFloatAccessor([.. Identity()], "MAT4");
        b.AddSkin([node], ibm);
        b.AddSkin([node], ibm);
        b.SetSceneRoots(node);

        var error = await Assert.That(() => GltfCook.Cook(GltfSceneReader.ReadGeometry(b.Build()))).Throws<InvalidDataException>();

        await Assert.That(error!.Message).Contains("one skeleton");
    }

    [Test]
    public async Task a_node_tree_past_ozz_s_joint_limit_is_refused_only_when_it_would_become_a_skeleton()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position));
        var roots = new int[SkeletonBlob.MaxJoints + 1];
        for (var i = 0; i < roots.Length; i++) roots[i] = b.AddNode(mesh: i == 0 ? mesh : null, name: $"n{i}");
        b.SetSceneRoots(roots);
        var rigid = b.Build();
        var times = b.AddFloatAccessor([0f, 1f], "SCALAR");
        var values = b.AddFloatAccessor([0f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        b.AddAnimation("nudge", (roots[1], "translation", times, values, null));
        var animated = b.Build();

        await Assert.That(GltfCook.Cook(GltfSceneReader.ReadGeometry(rigid)).Skeleton).IsNull();
        var error = await Assert.That(() => GltfCook.Cook(GltfSceneReader.ReadGeometry(animated))).Throws<InvalidDataException>();
        await Assert.That(error!.Message).Contains($"at most {SkeletonBlob.MaxJoints}");
    }

    [Test]
    public async Task a_rest_rotation_the_exporter_left_unnormalized_is_normalized_in_the_skeleton()
    {
        var b = new GlbTestBuilder();
        var position = b.AddFloatAccessor([0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        var mesh = b.AddMesh(GlbTestBuilder.Primitive(position));
        var node = b.AddNode(mesh: mesh, rotation: [0f, 0f, 1.4142135f, 1.4142135f], name: "Crate");   // length 2
        var times = b.AddFloatAccessor([0f, 1f], "SCALAR");
        var values = b.AddFloatAccessor([0f, 0f, 0f, 0f, 1f, 0f], "VEC3");
        b.AddAnimation("nudge", (node, "translation", times, values, null));
        b.SetSceneRoots(node);

        var cooked = GltfCook.Cook(GltfSceneReader.ReadGeometry(b.Build()));
        using var skeleton = OzzArchive.ReadSkeleton(cooked.Skeleton!);

        var rest = skeleton.Value.RestPoses[0].Rotation;
        await Assert.That(rest.Length()).IsEqualTo(1f).Within(1e-6f);
        await Assert.That(rest.Z).IsEqualTo(0.7071068f).Within(1e-6f);
    }

    private static float[] Identity() => [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
}
