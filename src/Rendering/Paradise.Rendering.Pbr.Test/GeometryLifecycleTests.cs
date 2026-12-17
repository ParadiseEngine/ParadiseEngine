using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging.Abstractions;
using Paradise.Rendering.Graph;

namespace Paradise.Rendering.Pbr.Test;

public class GeometryLifecycleTests
{
    private sealed class CallbackFeature(Action callback) : IRenderFeature
    {
        public FeatureDefinition Definition { get; } = new("test.resourceMutation", true, "Tests resource lifetime boundaries.");
        public FrameRequirements Requires => FrameRequirements.None;
        public void Setup(in FrameContext frame) => callback();
        public void Resize(uint width, uint height) { }
        public void Dispose() { }
    }

    [Test]
    public async Task material_variants_share_geometry_release_and_other_uploads_remain_live()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddDefaultMaterial(Vector4.One);
        var primitive = pbr.UploadPrimitive(vertices, indices, material, dynamic: true);
        var variant = primitive with { MaterialId = pbr.Materials.AddDefaultMaterial(new Vector4(1, 0, 0, 1)) };
        var survivor = pbr.UploadPrimitive(vertices, indices, material);

        await Assert.That(pbr.ReleasePrimitive(variant)).IsTrue();
        await Assert.That(pbr.ReleasePrimitive(primitive)).IsFalse();
        await Assert.That(backend.DestroyedBuffers[primitive.VertexBuffer]).IsEqualTo(1);
        await Assert.That(backend.DestroyedBuffers[primitive.IndexBuffer]).IsEqualTo(1);
        await Assert.That(backend.Buffers.ContainsKey(survivor.VertexBuffer)).IsTrue();
        await Assert.That(pbr.Materials.MaterialCount).IsEqualTo(2);
        await Assert.That(() => pbr.UpdatePrimitiveVertices(variant, vertices)).Throws<ObjectDisposedException>();
        var scene = new PbrScene();
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([variant]) });
        await Assert.That(() => pbr.RenderFrame(scene)).Throws<ObjectDisposedException>();
        scene.Instances.Clear();
        scene.GiGeometry.Instances.Add(new PbrInstance { Mesh = new PbrMesh([variant]) });
        await Assert.That(() => pbr.RenderFrame(scene)).Throws<ObjectDisposedException>();

        pbr.Dispose();
        await Assert.That(pbr.ReleasePrimitive(survivor)).IsFalse();
        await Assert.That(backend.ResourceCount).IsEqualTo(0);
    }

    /// <summary>A frame checks each mesh once however many instances share it, but checks it again every frame:
    /// a shared mesh whose geometry was released since the last frame is still caught, as a visible mesh and as a
    /// GI proxy, and a frame that threw leaves nothing behind that would let the next one skip a check.</summary>
    [Test]
    public async Task a_mesh_shared_by_many_instances_is_checked_again_each_frame()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddDefaultMaterial(Vector4.One);
        var shared = new PbrMesh([pbr.UploadPrimitive(vertices, indices, material)]);
        var doomed = pbr.UploadPrimitive(vertices, indices, material);
        var released = new PbrMesh([doomed]);
        var scene = new PbrScene();
        for (var i = 0; i < 8; i++)
            scene.Instances.Add(new PbrInstance { Mesh = shared, GiMesh = released, Model = Matrix4x4.CreateTranslation(i, 0, 0) });
        pbr.RenderFrame(scene);
        pbr.RenderFrame(scene);

        await Assert.That(pbr.ReleasePrimitive(doomed)).IsTrue();
        await Assert.That(() => pbr.RenderFrame(scene)).Throws<ObjectDisposedException>();
        foreach (var instance in scene.Instances) instance.GiMesh = null;
        scene.Instances.Add(new PbrInstance { Mesh = released });
        await Assert.That(() => pbr.RenderFrame(scene)).Throws<ObjectDisposedException>();
        scene.Instances.RemoveAt(scene.Instances.Count - 1);
        scene.GiGeometry.Instances.Add(new PbrInstance { Mesh = shared, GiMesh = released });
        await Assert.That(() => pbr.RenderFrame(scene)).Throws<ObjectDisposedException>();
        scene.GiGeometry.Instances.Clear();
        pbr.RenderFrame(scene);
    }

    [Test]
    public async Task foreign_or_rewritten_handles_cannot_release_another_upload()
    {
        var backend = new ResourceTrackingRenderer();
        using var first = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        using var second = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var (vertices, indices) = Procedural.UnitCube();
        var primitive = first.UploadPrimitive(vertices, indices, first.Materials.AddDefaultMaterial(Vector4.One));
        var other = second.UploadPrimitive(vertices, indices, second.Materials.AddDefaultMaterial(Vector4.One));

        await Assert.That(() => second.ReleasePrimitive(primitive)).Throws<ArgumentException>();
        await Assert.That(() => first.ReleasePrimitive(primitive with { VertexBuffer = other.VertexBuffer })).Throws<ArgumentException>();
        await Assert.That(backend.Buffers.ContainsKey(primitive.VertexBuffer)).IsTrue();
        await Assert.That(backend.Buffers.ContainsKey(other.VertexBuffer)).IsTrue();
        await Assert.That(first.ReleasePrimitive(primitive)).IsTrue();
        await Assert.That(second.ReleasePrimitive(other)).IsTrue();
    }

    [Test]
    public async Task failed_primitive_upload_rolls_back_allocations_and_accepts_a_later_upload()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddDefaultMaterial(Vector4.One);
        var resourceCount = backend.ResourceCount;
        backend.FailNextBufferName = "PbrIndices";
        await Assert.That(() => pbr.UploadPrimitive(vertices, indices, material)).Throws<InvalidOperationException>();
        await Assert.That(backend.ResourceCount).IsEqualTo(resourceCount);
        await Assert.That(() => pbr.UploadPrimitive(vertices, [uint.MaxValue, 0, 1], material)).Throws<ArgumentException>();
        await Assert.That(() => pbr.UploadSkinnedPrimitive(vertices.AsSpan(0, vertices.Length - 1), [], indices, material)).Throws<ArgumentException>();
        await Assert.That(backend.ResourceCount).IsEqualTo(resourceCount);
        var primitive = pbr.UploadPrimitive(vertices, indices, material);
        await Assert.That(primitive.TraceMesh).IsGreaterThan(0);
        await Assert.That(pbr.ReleasePrimitive(primitive)).IsTrue();
        await Assert.That(backend.ResourceCount).IsEqualTo(resourceCount);
    }

    [Test]
    public async Task failed_interleaved_skinned_upload_releases_only_its_partial_geometry()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var material = pbr.Materials.AddDefaultMaterial(Vector4.One);
        var vertices = new float[3 * 20];
        uint[] indices = [0, 1, 2];
        var resourceCount = backend.ResourceCount;
        await Assert.That(() => pbr.UploadSkinnedPrimitive(vertices.AsSpan(1), indices, material))
            .Throws<ArgumentException>();
        backend.FailNextBufferName = "PbrIndices";
        await Assert.That(() => pbr.UploadSkinnedPrimitive(vertices, indices, material))
            .Throws<InvalidOperationException>();
        await Assert.That(backend.ResourceCount).IsEqualTo(resourceCount);
        await Assert.That(pbr.Materials.MaterialCount).IsEqualTo(1);
        var primitive = pbr.UploadSkinnedPrimitive(vertices, indices, material);
        await Assert.That(primitive.Skinned).IsTrue();
        await Assert.That(pbr.ReleasePrimitive(primitive)).IsTrue();
        await Assert.That(backend.ResourceCount).IsEqualTo(resourceCount);
    }

    [Test]
    [Arguments("release")]
    [Arguments("upload")]
    [Arguments("dispose")]
    public async Task resource_mutation_during_a_frame_is_rejected_without_leaving_the_frame_guard_set(string operation)
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddDefaultMaterial(Vector4.One);
        var primitive = pbr.UploadPrimitive(vertices, indices, material);
        pbr.Pipeline.Add(new CallbackFeature(() =>
        {
            switch (operation)
            {
                case "release": pbr.ReleasePrimitive(primitive); break;
                case "upload": pbr.UploadPrimitive(vertices, indices, material); break;
                case "dispose": pbr.Dispose(); break;
            }
        }), PbrFeatureOrder.First);
        var scene = new PbrScene();
        scene.Instances.Add(new PbrInstance { Mesh = new PbrMesh([primitive]) });
        await Assert.That(() => pbr.RenderFrame(scene)).Throws<InvalidOperationException>().WithMessageContaining("between frames");
        await Assert.That(pbr.ReleasePrimitive(primitive)).IsTrue();
    }

    [Test]
    public async Task trace_removal_reclaims_buffers_rebases_survivors_and_never_reuses_stale_ids()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        using var trace = new TraceScene(backend, NullLogger.Instance);
        using var reference = new TraceScene(backend, NullLogger.Instance);
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddDefaultMaterial(Vector4.One);
        var removed = trace.AddMesh(vertices, 12, indices);
        var survivor = trace.AddMesh(vertices, 12, indices);
        var last = trace.AddMesh(vertices, 12, indices);
        var primitive = new PbrPrimitive(default, default, (uint)indices.Length, 0, 0, material, TraceMesh: survivor);
        var instance = new PbrInstance { Mesh = new PbrMesh([primitive]) };
        var draws = new List<FrameDraw> { (instance, primitive, 0) };
        trace.CompleteBuilds();
        trace.BuildFrame(draws, pbr.Materials);
        var oldBuffers = trace.Bindings()[..3].ToArray().Select(binding => binding.Raw.Buffer).ToArray();
        await Assert.That(trace.RemoveMesh(removed)).IsTrue();
        await Assert.That(trace.RemoveMesh(last)).IsTrue();
        await Assert.That(trace.RemoveMesh(removed)).IsFalse();
        await Assert.That(oldBuffers.All(buffer => !backend.Buffers.ContainsKey(buffer))).IsTrue();
        var added = trace.AddMesh(vertices, 12, indices);
        await Assert.That(added).IsGreaterThan(last);
        await Assert.That(trace.RemoveMesh(added)).IsTrue();
        await Assert.That(trace.MeshCount).IsEqualTo(1);

        trace.BuildFrame(draws, pbr.Materials);
        var referenceId = reference.AddMesh(vertices, 12, indices);
        reference.CompleteBuilds();
        reference.BuildFrame([(instance, primitive with { TraceMesh = referenceId }, 0)], pbr.Materials);
        for (var slot = 0; slot < 4; slot++)
        {
            var actual = backend.BufferData[trace.Bindings()[slot].Raw.Buffer];
            var expected = backend.BufferData[reference.Bindings()[slot].Raw.Buffer];
            await Assert.That(actual.AsSpan().SequenceEqual(expected)).IsTrue();
        }
        await Assert.That(() => trace.BuildFrame([(instance, primitive with { TraceMesh = removed }, 0)], pbr.Materials))
            .Throws<ArgumentException>().WithMessageContaining("not live");
    }

    /// <summary>Most hosts never trace, so an upload must not pay for a hierarchy: building starts with the
    /// first frame that traces, a mesh released before then is never built at all, a mesh joins a frame after its
    /// hierarchy is ready, and is traced a frame after the instance hierarchy over it is. Until then the probe volume
    /// already fits it.</summary>
    [Test]
    public async Task trace_hierarchies_start_with_the_first_frame_that_traces_and_join_once_built()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        using var trace = new TraceScene(backend, NullLogger.Instance);
        using var gate = new ManualResetEventSlim();
        var started = 0;
        trace.BeforeBuildForTest = _ =>
        {
            Interlocked.Increment(ref started);
            gate.Wait();
        };
        var (vertices, indices) = Procedural.UnitCube();
        var material = pbr.Materials.AddDefaultMaterial(Vector4.One);
        var mesh = trace.AddMesh(vertices, 12, indices);
        var released = trace.AddMesh(vertices, 12, indices);

        await Assert.That(trace.MeshCount).IsEqualTo(2);
        await Assert.That(trace.PendingMeshCount).IsEqualTo(0);
        await Assert.That(trace.RemoveMesh(released)).IsTrue();

        var primitive = new PbrPrimitive(default, default, (uint)indices.Length, 0, 0, material, TraceMesh: mesh);
        var instance = new PbrInstance { Mesh = new PbrMesh([primitive]) };
        trace.BuildFrame([(instance, primitive, 0)], pbr.Materials);

        await Assert.That(trace.PendingMeshCount).IsEqualTo(1);
        await Assert.That(trace.BuiltMeshCount).IsEqualTo(0);
        await Assert.That(trace.InstanceCount).IsEqualTo(0);
        await Assert.That(trace.SceneBounds.Min).IsEqualTo(new Vector3(-0.5f));
        await Assert.That(trace.SceneBounds.Max).IsEqualTo(new Vector3(0.5f));

        gate.Set();
        trace.WaitForBuildsForTest();
        await Assert.That(trace.BuiltMeshCount).IsEqualTo(0);
        trace.BuildFrame([(instance, primitive, 0)], pbr.Materials);

        await Assert.That(Volatile.Read(ref started)).IsEqualTo(1);
        await Assert.That(trace.BuiltMeshCount).IsEqualTo(1);
        // The instance hierarchy over it builds on a worker meanwhile; the volume keeps fitting the mesh.
        await Assert.That(trace.InstanceCount).IsEqualTo(0);
        await Assert.That(trace.SceneBounds.Min).IsEqualTo(new Vector3(-0.5f));
        await Assert.That(trace.SceneBounds.Max).IsEqualTo(new Vector3(0.5f));

        trace.WaitForHierarchiesForTest();
        trace.BuildFrame([(instance, primitive, 0)], pbr.Materials);

        await Assert.That(trace.InstanceCount).IsEqualTo(1);
        await Assert.That(trace.PendingHierarchyCount).IsEqualTo(0);
        await Assert.That(trace.SceneBounds.Min).IsEqualTo(new Vector3(-0.5f));
        await Assert.That(trace.SceneBounds.Max).IsEqualTo(new Vector3(0.5f));
    }

    [Test]
    public async Task trace_material_storage_stays_bounded_when_material_ids_are_retired()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        using var trace = new TraceScene(backend, NullLogger.Instance);
        var (vertices, indices) = Procedural.UnitCube();
        var mesh = trace.AddMesh(vertices, 12, indices);
        trace.CompleteBuilds();
        var primitive = new PbrPrimitive(default, default, (uint)indices.Length, 0, 0, -1, TraceMesh: mesh);
        var instance = new PbrInstance { Mesh = new PbrMesh([primitive]) };
        var previousId = -1;
        var vertexBuffer = default(BufferHandle);
        for (var i = 0; i < 64; i++)
        {
            var color = new Vector4(i / 64f, 0.25f, 0.75f, 1);
            var material = pbr.Materials.AddDefaultMaterial(color);
            await Assert.That(material).IsGreaterThan(previousId);
            trace.BuildFrame([(instance, primitive with { MaterialId = material }, 0)], pbr.Materials);
            var bindings = trace.Bindings().ToArray();
            var uploadedInstance = MemoryMarshal.Read<TraceInstanceGpu>(backend.BufferData[bindings[3].Raw.Buffer]);
            var uploadedMaterial = MaterialAt(backend, trace, 0);
            await Assert.That(uploadedInstance.Material).IsEqualTo(0u);
            await Assert.That(uploadedMaterial.BaseColor.X).IsEqualTo(color.X);
            await Assert.That(uploadedMaterial.BaseColor.Y).IsEqualTo(color.Y);
            await Assert.That(trace.MaterialCapacityForTest).IsEqualTo(1);
            await Assert.That(backend.Buffers[bindings[2].Raw.Buffer].Size).IsEqualTo((ulong)(trace.MaterialBaseForTest + 2) * 16);
            if (i > 0) await Assert.That(bindings[2].Raw.Buffer).IsEqualTo(vertexBuffer);
            vertexBuffer = bindings[2].Raw.Buffer;
            await Assert.That(pbr.Materials.ReleaseMaterial(material)).IsTrue();
            previousId = material;
        }
        trace.BuildFrame([], pbr.Materials);
        await Assert.That(trace.InstanceCount).IsEqualTo(0);
    }

    [Test]
    public async Task changed_material_mapping_updates_an_unchanged_gi_participant()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        using var trace = new TraceScene(backend, NullLogger.Instance);
        var (vertices, indices) = Procedural.UnitCube();
        var mesh = trace.AddMesh(vertices, 12, indices);
        trace.CompleteBuilds();
        var visibleMaterial = pbr.Materials.AddDefaultMaterial(new Vector4(1, 0, 0, 1));
        var giMaterial = pbr.Materials.AddDefaultMaterial(new Vector4(0, 1, 0, 1));
        var visiblePrimitive = new PbrPrimitive(default, default, (uint)indices.Length, 0, 0, visibleMaterial, TraceMesh: mesh);
        var giPrimitive = visiblePrimitive with { MaterialId = giMaterial };
        var visible = new PbrInstance { Mesh = new PbrMesh([visiblePrimitive]) };
        var scene = new PbrScene();
        scene.GiGeometry.IncludeSceneInstances = false;
        scene.GiGeometry.Instances.Add(new PbrInstance { Mesh = new PbrMesh([giPrimitive]) });
        trace.BuildFrame([(visible, visiblePrimitive, 0)], pbr.Materials, scene);
        var giBuffer = trace.Bindings(globalIllumination: true)[3].Raw.Buffer;
        await Assert.That(MemoryMarshal.Read<TraceInstanceGpu>(backend.BufferData[giBuffer]).Material).IsEqualTo(1u);

        trace.BuildFrame([], pbr.Materials, scene);
        await Assert.That(trace.Bindings(globalIllumination: true)[3].Raw.Buffer).IsEqualTo(giBuffer);
        await Assert.That(MemoryMarshal.Read<TraceInstanceGpu>(backend.BufferData[giBuffer]).Material).IsEqualTo(0u);
        var material = MaterialAt(backend, trace, 0);
        await Assert.That(material.BaseColor.X).IsEqualTo(0f);
        await Assert.That(material.BaseColor.Y).IsEqualTo(1f);
        await Assert.That(trace.MaterialCapacityForTest).IsEqualTo(2);
    }

    /// <summary>The material table follows the vertices in the vertex buffer, from the base the trace uniforms carry.</summary>
    private static TraceMaterialGpu MaterialAt(ResourceTrackingRenderer backend, TraceScene trace, int slot)
    {
        var vertices = backend.BufferData[trace.Bindings()[2].Raw.Buffer];
        var uniforms = MemoryMarshal.Read<TraceUniformsGpu>(backend.BufferData[trace.Bindings()[4].Raw.Buffer]);
        return MemoryMarshal.Read<TraceMaterialGpu>(vertices.AsSpan((int)(uniforms.MaterialBase * 16) + slot * 32));
    }
}
