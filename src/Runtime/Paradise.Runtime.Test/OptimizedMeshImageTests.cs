using System.Numerics;
using Paradise.Assets.Documents;
using Paradise.Assets.Mesh;
using Paradise.Assets.Pipeline;
using Paradise.Assets.Pipeline.Test;
using Paradise.Assets.Project;
using Paradise.Authoring;
using Paradise.Features;
using Paradise.Rendering;
using Paradise.Rendering.Pbr;
using Paradise.Rendering.WebGPU;
using Paradise.Runtime.Pbr;
using Zio;
using Zio.FileSystems;

namespace Paradise.Runtime.Test;

/// <summary>A mesh cooked with <c>[mesh] optimize</c> draws the image it draws without, through the loader and renderer a game uses (#315).</summary>
[NotInParallel]
public class OptimizedMeshImageTests
{
    private const uint Size = 96;

    // Every frame here compiles the same programs, which on D3D12 takes longer than drawing them.
    private static readonly WebGpuPipelineCache s_pipelines = new();
    private static readonly AssetProjectLayout s_layout = new("/game");

    /// <summary>The build's blob of the fixture's rigid (<c>.mesh</c>) or skinned (<c>.skinnedmesh</c>) model.</summary>
    private static byte[] Build(bool skinned, CanonicalTomlTable? settings)
    {
        using var fileSystem = new MemoryFileSystem();
        fileSystem.CreateDirectory("/game/assets/models");
        AssetReference Write(string path, string? importer, byte[] bytes, CanonicalTomlTable? mesh = null)
        {
            UPath asset = $"/game/assets/{path}";
            fileSystem.WriteAllBytes(asset, bytes);
            var meta = SidecarMeta.Mint();
            meta.Importer = importer;
            if (mesh is not null) meta.SetSetting(MeshImportSettings.Domain, mesh);
            meta.Save(fileSystem, SidecarMeta.PathFor(asset));
            return new AssetReference(meta.Guid, path);
        }

        Write("project.toml", null, "name = \"images\"\nschema_version = 1\n"u8.ToArray());
        var model = Write("models/model.glb", "glb", skinned ? OptimizableMeshes.SkinnedGlb() : OptimizableMeshes.RigidGlb());
        if (skinned)
        {
            var skeleton = Write("models/model.skeleton", "animation", new MeshReferenceDocument(model, MeshSlot.Skeleton).WriteBytes());
            Write("models/model.skinnedmesh", "skinnedmesh", new MeshReferenceDocument(model, MeshSlot.SkinnedMesh, Skeleton: skeleton).WriteBytes(), settings);
        }
        else
        {
            Write("models/model.mesh", "mesh", new MeshReferenceDocument(model, MeshSlot.Mesh).WriteBytes(), settings);
        }

        var result = new BuildRunner(fileSystem, s_layout, null).Run();
        if (!result.Succeeded) throw new InvalidOperationException(string.Join("\n", result.Errors));
        return fileSystem.ReadAllBytes(skinned ? "/game/build/models/model.skinnedmesh" : "/game/build/models/model.mesh");
    }

    /// <summary>White, with every other texel column transparent.</summary>
    private static CompressedTextureData Stripes()
    {
        const int width = 16;
        var data = new byte[width * 4];
        for (var x = 0; x < width; x++)
        {
            data[x * 4] = data[x * 4 + 1] = data[x * 4 + 2] = 255;
            data[x * 4 + 3] = x % 2 == 0 ? (byte)255 : (byte)0;
        }

        return new CompressedTextureData(data, width, 1, TextureFormat.Rgba8UnormSrgb, 1, 1, 4,
            [new CompressedTextureMipLevel(width, 1, 0, data.Length, data.Length, 1, width, 1)]);
    }

    private static byte[] Draw(WebGpuRenderer backend, byte[] blob, PbrAlphaMode mode)
    {
        using var renderer = new PbrRenderer(backend, new FeatureSwitches(), Size, Size);
        int[] materials =
        [
            .. new[] { new Vector4(0.9f, 0.4f, 0.2f, 0.5f), new Vector4(0.2f, 0.5f, 0.9f, 0.5f) }.Select(color => renderer.Materials.AddMaterial(
                new PbrMaterialDesc { AlphaMode = mode, BaseColorFactor = mode == PbrAlphaMode.Blend ? color : color with { W = 1f }, RoughnessFactor = 0.6f },
                mode == PbrAlphaMode.Mask ? new PbrMaterialTextures { BaseColor = Stripes() } : default)),
        ];
        var type = new PbrMeshAssetType(renderer, (_, slot) => materials[slot]);
        var mesh = type.Upload(type.Decode("/model", blob));
        var offset = -1;
        if (mesh.Skin is { } skin)
        {
            var stager = new JointPaletteStager(renderer);
            stager.Begin();
            Matrix4x4[] pose = [.. Enumerable.Range(0, 8).Select(joint => Matrix4x4.CreateRotationZ(0.15f * joint) * Matrix4x4.CreateTranslation(0f, 0.2f * joint, 0f))];
            offset = stager.Stage(pose, skin.Joints, skin.InverseBindMatrices);
        }

        // Low over the ground, so that bumps hide one another and blended triangles overlap.
        var eye = new Vector3(4.5f, 1.9f, 5f);
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                Position = eye,
                View = PbrMath.LookAt(eye, new Vector3(1.8f, 0.6f, 0.6f), Vector3.UnitY),
                Projection = PbrMath.Perspective(MathF.PI / 3f, 1f, 0.1f, 50f),
            },
            Ambient = new PbrAmbient { Sky = new Vector3(0.3f), Flat = true },
            Tonemap = new PbrTonemap { Mode = PbrTonemapMode.Linear },
        };
        scene.Lights.Add(new PbrLight { Type = PbrLightType.Directional, Direction = Vector3.Normalize(new Vector3(0.5f, 1f, 0.3f)), Intensity = 2f, CastsShadows = true });
        scene.Instances.Add(new PbrInstance { Mesh = mesh.Mesh, JointOffset = offset });
        renderer.RenderFrame(scene);
        var pixels = backend.ReadbackColor(out _, out _).ToArray();
        type.Unload(mesh);
        return pixels;
    }

    [Test]
    [Arguments(false, PbrAlphaMode.Opaque, true)]
    [Arguments(false, PbrAlphaMode.Mask, true)]
    [Arguments(true, PbrAlphaMode.Opaque, true)]
    // The policy for blended geometry: keep the triangle order (docs/development/assets-animation.md, Mesh optimization).
    [Arguments(false, PbrAlphaMode.Blend, false)]
    public async Task an_optimized_mesh_draws_the_same_image(bool skinned, PbrAlphaMode mode, bool reorder)
    {
        if (Environment.GetEnvironmentVariable("PARADISE_SKIP_PBR_GPU") == "1")
        {
            Skip.Test("PBR GPU rendering runs on another CI lane (PARADISE_SKIP_PBR_GPU).");
            return;
        }

        var plain = Build(skinned, null);
        var optimized = Build(skinned, new CanonicalTomlTable { { MeshImportSettings.OptimizeKey, true }, { MeshImportSettings.VertexCacheKey, reorder } });
        await Assert.That(optimized.Length).IsLessThan(plain.Length);

        byte[] before, after;
        try
        {
            using var backend = GpuRequirement.Accept(WebGpuRenderer.CreateHeadless(new WebGpuRendererOptions { PipelineCache = s_pipelines }, Size, Size));
            // The Windows lane draws this on WARP, beside other suites on every core.
            backend.ReadbackTimeout = TimeSpan.FromSeconds(60);
            before = Draw(backend, plain, mode);
            after = Draw(backend, optimized, mode);
        }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return;
        }

        var background = BitConverter.ToUInt32(before);
        var covered = Enumerable.Range(0, before.Length / 4).Count(pixel => BitConverter.ToUInt32(before, pixel * 4) != background);
        var changed = Enumerable.Range(0, before.Length / 4).Count(pixel => BitConverter.ToUInt32(before, pixel * 4) != BitConverter.ToUInt32(after, pixel * 4));
        await Assert.That(covered).IsGreaterThan(before.Length / 4 / 20);
        await Assert.That(changed).IsEqualTo(0);
    }
}
