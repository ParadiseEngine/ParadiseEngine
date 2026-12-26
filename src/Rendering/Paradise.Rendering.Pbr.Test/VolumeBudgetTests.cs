using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>How many decals and fog volumes a frame holds (#621): the host's budgets, what is past them counted and
/// logged where a frame threw before, buffers that follow the frames, and what each frame tells binning and its readers
/// about the sets. On a renderer that draws nothing: what the GPU makes of it is <see cref="FroxelVolumeTests"/>'.</summary>
public class VolumeBudgetTests
{
    private sealed class Capture : ILogger
    {
        public List<string> Warnings { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning) Warnings.Add(formatter(state, exception));
        }
    }

    // A 16x16 frame is one tile: 32 froxels, records 1 to 32 the lights'.
    private const int Froxels = ClusterBinning.ZSlices;

    private static PbrScene Scene(int decals = 0, int fogVolumes = 0, PbrFogIntegration integration = PbrFogIntegration.Froxels)
    {
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = Matrix4x4.Identity,
                Projection = PbrMath.Perspective(1f, 1f, 0.1f, 100f),
            },
            Fog = new PbrFog { Enabled = fogVolumes > 0, Integration = integration },
        };
        var material = new PbrDecalMaterial();
        for (var i = 0; i < decals; i++)
            scene.Decals.Volumes.Add(new PbrDecal { Material = material, Model = Matrix4x4.CreateTranslation(i * 0.01f, 0f, -5f) });
        for (var i = 0; i < fogVolumes; i++)
            scene.FogVolumes.Add(new PbrFogVolume { Transform = Matrix4x4.CreateTranslation(i * 0.01f, 0f, -5f) });
        return scene;
    }

    private static T Read<T>(ResourceTrackingRenderer backend, string buffer) where T : unmanaged =>
        MemoryMarshal.Read<T>(backend.BufferData[backend.Buffers.Single(entry => entry.Value.Name == buffer).Key]);

    private static ulong Size(ResourceTrackingRenderer backend, string buffer) =>
        backend.Buffers.Single(entry => entry.Value.Name == buffer).Value.Size;

    [Test]
    public async Task decals_past_the_budget_are_counted_and_logged_once_until_they_fit_again()
    {
        var log = new Capture();
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16, logger: log);
        var decals = pbr.Pipeline.Find<DecalFeature>()!;
        var scene = Scene(decals: PbrRenderer.DefaultDecalBudget + 44);
        // Neither kind counts against the budget, nor as left out.
        scene.Decals.Volumes.Insert(0, new PbrDecal { Material = new(), Enabled = false });
        scene.Decals.Volumes.Insert(1, new PbrDecal { Material = new(), Model = Matrix4x4.CreateScale(0f) });

        pbr.RenderFrame(scene);
        pbr.RenderFrame(scene);
        await Assert.That(pbr.DecalBudget).IsEqualTo(256);
        await Assert.That(pbr.LastDroppedDecals).IsEqualTo(44);
        await Assert.That(decals.ActiveDecalCount).IsEqualTo(256);
        await Assert.That(Read<Vector4>(backend, "PbrDecalUniforms").X).IsEqualTo(256f);
        await Assert.That(log.Warnings.Count).IsEqualTo(1);
        await Assert.That(log.Warnings[0]).Contains("300 valid, enabled decals").And.Contains("budget is 256").And.Contains("44 of them");

        pbr.DecalBudget = PbrDecals.MaxDecals;
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastDroppedDecals).IsEqualTo(0);
        await Assert.That(decals.ActiveDecalCount).IsEqualTo(300);

        pbr.DecalBudget = 10;
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastDroppedDecals).IsEqualTo(290);
        await Assert.That(decals.ActiveDecalCount).IsEqualTo(10);
        await Assert.That(log.Warnings.Count).IsEqualTo(2);

        scene.Decals.Enabled = false;
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastDroppedDecals).IsEqualTo(0);
        await Assert.That(decals.ActiveDecalCount).IsEqualTo(0);
    }

    /// <summary>The budget keeps the first volumes of the list, and paints the ones it keeps in their order: a volume
    /// that paints last but stands past the budget is left out.</summary>
    [Test]
    public async Task the_budget_keeps_the_first_volumes_and_paints_those_in_order()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16) { DecalBudget = 3 };
        var scene = Scene(decals: 5);
        for (var i = 0; i < 5; i++)
        {
            scene.Decals.Volumes[i].Order = -i;
            scene.Decals.Volumes[i].Opacity = (i + 1) / 8f;
        }
        pbr.RenderFrame(scene);
        var packed = MemoryMarshal.Cast<byte, DecalDataGpu>(backend.BufferData[backend.Buffers.Single(entry => entry.Value.Name == "PbrDecals").Key]).ToArray();
        await Assert.That(pbr.LastDroppedDecals).IsEqualTo(2);
        await Assert.That((packed[0].Factors.W, packed[1].Factors.W, packed[2].Factors.W)).IsEqualTo((3 / 8f, 2 / 8f, 1 / 8f));
    }

    [Test]
    public async Task decals_whose_material_the_array_cannot_hold_are_counted_and_reported()
    {
        var log = new Capture();
        using var pbr = new PbrRenderer(new ResourceTrackingRenderer(), new FeatureSwitches(), 16, 16, logger: log);
        var decals = pbr.Pipeline.Find<DecalFeature>()!;
        var scene = Scene();
        for (var i = 0; i < DecalAtlas.MaxMaterials + 15; i++)
            scene.Decals.Volumes.Add(new PbrDecal { Material = new PbrDecalMaterial { Roughness = i / 200f } });
        // A material the array already holds draws, wherever its volume stands.
        scene.Decals.Volumes.Add(new PbrDecal { Material = scene.Decals.Volumes[0].Material });

        pbr.RenderFrame(scene);
        pbr.RenderFrame(scene);
        await Assert.That(decals.ResidentMaterialCount).IsEqualTo(85);
        await Assert.That(decals.ActiveDecalCount).IsEqualTo(86);
        await Assert.That(pbr.LastDroppedDecals).IsEqualTo(15);
        await Assert.That(log.Warnings.Count).IsEqualTo(1);
        await Assert.That(log.Warnings[0]).Contains("85 materials").And.Contains("15 decals");
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(1025)]
    public async Task a_budget_no_frame_can_hold_is_refused(int budget)
    {
        using var pbr = new PbrRenderer(new ResourceTrackingRenderer(), new FeatureSwitches(), 16, 16);
        await Assert.That(() => pbr.DecalBudget = budget).Throws<ArgumentOutOfRangeException>();
        await Assert.That(() => pbr.FogVolumeBudget = budget).Throws<ArgumentOutOfRangeException>();
        await Assert.That(pbr.DecalBudget).IsEqualTo(PbrRenderer.DefaultDecalBudget);
        await Assert.That(pbr.FogVolumeBudget).IsEqualTo(PbrRenderer.DefaultFogVolumeBudget);
    }

    /// <summary>The budgets reserve nothing: the decals' buffer starts at the 32 it always held and doubles when a
    /// frame holds more, and binning's box table follows the decals and fog volumes together.</summary>
    [Test]
    public async Task buffers_grow_with_what_a_frame_holds_and_not_with_the_budget()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16) { DecalBudget = PbrDecals.MaxDecals, FogVolumeBudget = PbrFogVolume.MaxPerScene };
        var decals = pbr.Pipeline.Find<DecalFeature>()!;
        var fog = pbr.Pipeline.Find<FroxelFogFeature>()!;
        var decalBytes = (ulong)Marshal.SizeOf<DecalDataGpu>();

        pbr.RenderFrame(Scene(decals: 32, fogVolumes: 16));
        await Assert.That(decals.DecalCapacity).IsEqualTo(32);
        await Assert.That(Size(backend, "PbrDecals")).IsEqualTo(32 * decalBytes);
        await Assert.That(Size(backend, "PbrFogVolumes")).IsEqualTo(16 * (ulong)Marshal.SizeOf<FogVolumeGpu>());
        await Assert.That(fog.VolumeCount).IsEqualTo(16);

        pbr.RenderFrame(Scene(decals: 33, fogVolumes: 17));
        await Assert.That(decals.DecalCapacity).IsEqualTo(64);
        await Assert.That(Size(backend, "PbrDecals")).IsEqualTo(64 * decalBytes);
        await Assert.That(Size(backend, "PbrFogVolumes")).IsEqualTo(32 * (ulong)Marshal.SizeOf<FogVolumeGpu>());
        await Assert.That(fog.VolumeCount).IsEqualTo(17);

        pbr.RenderFrame(Scene(decals: PbrDecals.MaxDecals, fogVolumes: PbrFogVolume.MaxPerScene));
        await Assert.That(decals.ActiveDecalCount).IsEqualTo(PbrDecals.MaxDecals);
        await Assert.That(Size(backend, "PbrDecals")).IsEqualTo(1024 * decalBytes);
        await Assert.That(Size(backend, "PbrLightCullBoxes")).IsEqualTo(2048 * (ulong)Marshal.SizeOf<CullBoxGpu>());
        await Assert.That(pbr.LastDroppedDecals + pbr.LastDroppedFogVolumes).IsEqualTo(0);

        pbr.RenderFrame(Scene(decals: 3));
        await Assert.That(decals.ActiveDecalCount).IsEqualTo(3);
        await Assert.That(Size(backend, "PbrDecals")).IsEqualTo(1024 * decalBytes);
    }

    [Test]
    [Arguments(PbrFogIntegration.Froxels)]
    [Arguments(PbrFogIntegration.RayMarch)]
    public async Task fog_volumes_past_the_budget_are_counted_and_logged_once_until_they_fit_again(PbrFogIntegration integration)
    {
        var log = new Capture();
        using var pbr = new PbrRenderer(new ResourceTrackingRenderer(), new FeatureSwitches(), 16, 16, logger: log);
        int Held() => integration == PbrFogIntegration.Froxels
            ? pbr.Pipeline.Find<FroxelFogFeature>()!.VolumeCount : pbr.Pipeline.Find<RayMarchFogFeature>()!.VolumeCount;
        var scene = Scene(fogVolumes: PbrRenderer.DefaultFogVolumeBudget + 44, integration: integration);

        pbr.RenderFrame(scene);
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastDroppedFogVolumes).IsEqualTo(44);
        await Assert.That(Held()).IsEqualTo(256);
        await Assert.That(log.Warnings.Count).IsEqualTo(1);
        await Assert.That(log.Warnings[0]).Contains("300 fog volumes").And.Contains("budget is 256").And.Contains("last 44");

        pbr.FogVolumeBudget = PbrFogVolume.MaxPerScene;
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastDroppedFogVolumes).IsEqualTo(0);
        await Assert.That(Held()).IsEqualTo(300);

        pbr.FogVolumeBudget = 10;
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastDroppedFogVolumes).IsEqualTo(290);
        await Assert.That(Held()).IsEqualTo(10);
        await Assert.That(log.Warnings.Count).IsEqualTo(2);

        // Volumes in a scene without fog are not left out of anything.
        scene.Fog = scene.Fog with { Enabled = false };
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastDroppedFogVolumes).IsEqualTo(0);
        await Assert.That(Held()).IsEqualTo(0);
    }

    /// <summary>What a frame tells binning, and what binning tells the readers: each kind's boxes in slot order, the
    /// record its table starts at (after the lights' and only where the frame has the kind), and whether its sets hold
    /// lists; nothing of it in a frame without the light grid, where the readers walk every slot.</summary>
    [Test]
    public async Task a_frame_tells_binning_its_boxes_and_its_readers_where_the_sets_are()
    {
        var backend = new ResourceTrackingRenderer();
        var switches = new FeatureSwitches();
        using var pbr = new PbrRenderer(backend, switches, 16, 16);
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;

        pbr.RenderFrame(Scene());
        var cull = Read<LightCullUniformsGpu>(backend, "PbrLightCullUniforms");
        await Assert.That((cull.Decals.Records, cull.FogVolumes.Records, cull.Lists)).IsEqualTo((0u, 0u, 0u));
        await Assert.That(culling.Tables.RecordsWords).IsEqualTo(FroxelLightLayout.RecordsWords(Froxels));
        await Assert.That(Read<Vector4>(backend, "PbrDecalUniforms")).IsEqualTo(Vector4.Zero);

        pbr.RenderFrame(Scene(decals: 40, fogVolumes: 20));
        cull = Read<LightCullUniformsGpu>(backend, "PbrLightCullUniforms");
        await Assert.That((cull.Decals.First, cull.Decals.End, cull.Decals.FirstListed, cull.Decals.Records)).IsEqualTo((0u, 40u, 40u, 1u + Froxels));
        await Assert.That((cull.FogVolumes.First, cull.FogVolumes.End, cull.FogVolumes.FirstListed, cull.FogVolumes.Records))
            .IsEqualTo((40u, 60u, 60u, 1u + 2 * Froxels));
        await Assert.That((cull.FogColumns, cull.Lists)).IsEqualTo((0u, 0u));
        await Assert.That(culling.DecalBoxesForTest.Length).IsEqualTo(40);
        await Assert.That(culling.FogVolumeBoxesForTest[19].Slot).IsEqualTo(19u);
        await Assert.That(culling.FirstFroxelSlotWord).IsEqualTo(FroxelLightLayout.RecordsWords(3 * Froxels));
        await Assert.That(Read<Vector4>(backend, "PbrDecalUniforms")).IsEqualTo(new Vector4(40f, 1 + Froxels, 0f, 0f));
        var fog = Read<FogUniformsGpu>(backend, "PbrFogUniforms");
        await Assert.That((fog.Scattering.W, fog.VolumeRecords, fog.VolumeLists)).IsEqualTo((20f, 1u + 2 * Froxels, 0u));

        // Past the masks a kind's sets hold lists, and the frame reserves their words.
        pbr.RenderFrame(Scene(decals: 70, fogVolumes: 20));
        cull = Read<LightCullUniformsGpu>(backend, "PbrLightCullUniforms");
        await Assert.That((cull.Decals.End, cull.Decals.FirstListed, cull.Lists)).IsEqualTo((70u, 64u, 1u));
        await Assert.That(Read<Vector4>(backend, "PbrDecalUniforms")).IsEqualTo(new Vector4(70f, 1 + Froxels, 1f, 0f));
        await Assert.That(Read<FogUniformsGpu>(backend, "PbrFogUniforms").VolumeLists).IsEqualTo(0u);
        await Assert.That(Read<uint>(backend, "PbrLightCullCursor")).IsEqualTo((uint)culling.FirstFroxelSlotWord);

        // Fog volumes alone take the records just after the lights'.
        pbr.RenderFrame(Scene(fogVolumes: 5));
        await Assert.That(Read<FogUniformsGpu>(backend, "PbrFogUniforms").VolumeRecords).IsEqualTo(1u + Froxels);
        await Assert.That(Read<Vector4>(backend, "PbrDecalUniforms")).IsEqualTo(Vector4.Zero);

        // Without the light grid the readers are told of no sets, and walk every slot.
        switches.Set(PbrFeatures.LightCulling.Id, false);
        pbr.RenderFrame(Scene(decals: 70, fogVolumes: 70));
        await Assert.That(Read<Vector4>(backend, "PbrDecalUniforms")).IsEqualTo(new Vector4(70f, 0f, 0f, 0f));
        fog = Read<FogUniformsGpu>(backend, "PbrFogUniforms");
        await Assert.That((fog.Scattering.W, fog.VolumeRecords, fog.VolumeLists)).IsEqualTo((70f, 0u, 0u));

        // Nor with the decals switched off: light culling then bins none.
        switches.Set(PbrFeatures.LightCulling.Id, true);
        switches.Set(PbrFeatures.Decals.Id, false);
        pbr.RenderFrame(Scene(decals: 70));
        await Assert.That(Read<LightCullUniformsGpu>(backend, "PbrLightCullUniforms").Decals.Records).IsEqualTo(0u);
        await Assert.That(Read<Vector4>(backend, "PbrDecalUniforms")).IsEqualTo(Vector4.Zero);
    }

    /// <summary>The texture array follows the frame's materials: an enabled scene whose decals are all gone gives it
    /// back, and a disabled one keeps it for when it returns.</summary>
    [Test]
    public async Task the_decal_array_is_given_back_when_the_decals_go_and_kept_while_they_are_disabled()
    {
        using var pbr = new PbrRenderer(new ResourceTrackingRenderer(), new FeatureSwitches(), 16, 16);
        var decals = pbr.Pipeline.Find<DecalFeature>()!;
        var scene = Scene(decals: 3);
        scene.Decals.Volumes.Add(new PbrDecal { Material = new PbrDecalMaterial { Roughness = 0.5f } });

        pbr.RenderFrame(scene);
        await Assert.That(decals.ResidentMaterialCount).IsEqualTo(2);

        scene.Decals.Enabled = false;
        pbr.RenderFrame(scene);
        await Assert.That(decals.ActiveDecalCount).IsEqualTo(0);
        await Assert.That(decals.ResidentMaterialCount).IsEqualTo(2);

        scene.Decals.Enabled = true;
        scene.Decals.Volumes.Clear();
        pbr.RenderFrame(scene);
        await Assert.That(decals.ActiveDecalCount).IsEqualTo(0);
        await Assert.That(decals.ResidentMaterialCount).IsEqualTo(0);
    }

    /// <summary>Sets that would pass what a storage binding holds are the decals' and the fog volumes' to give up
    /// first: their readers then test every one, and the lights keep their grid. Lights whose own lists do not fit
    /// leave the frame unbinned, as before.</summary>
    [Test]
    public async Task sets_past_the_binding_limit_leave_the_decals_and_fog_volumes_unbinned_before_the_lights()
    {
        var log = new Capture();
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16, logger: log);
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        culling.MaskedSlots = 0;
        var scene = Scene(decals: 40, fogVolumes: 20);
        for (var i = 0; i < 3; i++) scene.Lights.Add(new PbrLight { Type = PbrLightType.Point, Range = 1f });

        pbr.RenderFrame(scene);
        await Assert.That((culling.Active, culling.Tables.Decals, culling.Tables.FogVolumes)).IsEqualTo((true, true, true));

        // Room for the lights' records and for three lights in every froxel's list, and for no other table.
        culling.ListBytesLimit = (FroxelLightLayout.RecordsWords(Froxels) + 64) * sizeof(uint);
        pbr.RenderFrame(scene);
        pbr.RenderFrame(scene);
        await Assert.That((culling.Active, culling.Tables.Decals, culling.Tables.FogVolumes)).IsEqualTo((true, false, false));
        await Assert.That(culling.LightsForTest.Length).IsEqualTo(3);
        await Assert.That(culling.DecalBoxesForTest.Length).IsEqualTo(0);
        var cull = Read<LightCullUniformsGpu>(backend, "PbrLightCullUniforms");
        await Assert.That((cull.Decals.Records, cull.Decals.End, cull.FogVolumes.Records, cull.FogVolumes.End)).IsEqualTo((0u, 0u, 0u, 0u));
        await Assert.That(Read<Vector4>(backend, "PbrDecalUniforms")).IsEqualTo(new Vector4(40f, 0f, 0f, 0f));
        var fog = Read<FogUniformsGpu>(backend, "PbrFogUniforms");
        await Assert.That((fog.Scattering.W, fog.VolumeRecords)).IsEqualTo((20f, 0u));
        await Assert.That(log.Warnings.Count).IsEqualTo(1);
        await Assert.That(log.Warnings[0]).Contains("40 decals").And.Contains("20 fog volumes").And.Contains("test every decal and fog volume");

        culling.ListBytesLimit = LightCullingFeature.MaxListBytes;
        pbr.RenderFrame(scene);
        await Assert.That((culling.Active, culling.Tables.Decals, culling.Tables.FogVolumes)).IsEqualTo((true, true, true));

        culling.ListBytesLimit = 16;
        pbr.RenderFrame(scene);
        await Assert.That(culling.Active).IsFalse();
        await Assert.That(Read<Vector4>(backend, "PbrDecalUniforms")).IsEqualTo(new Vector4(40f, 0f, 0f, 0f));
        await Assert.That(log.Warnings.Count).IsEqualTo(3);
        await Assert.That(log.Warnings[2]).Contains("3 lights").And.Contains("shade every light everywhere");
    }

    /// <summary>A marched fog's sets are a screen tile's: one record in a frame of one tile, after the decals'.</summary>
    [Test]
    public async Task a_marched_frame_asks_for_its_fog_volumes_a_tile()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        pbr.RenderFrame(Scene(decals: 3, fogVolumes: 70, integration: PbrFogIntegration.RayMarch));
        var cull = Read<LightCullUniformsGpu>(backend, "PbrLightCullUniforms");
        await Assert.That((cull.FogColumns, cull.FogVolumes.Records, cull.FogVolumes.FirstListed)).IsEqualTo((1u, 1u + 2 * Froxels, 3u + 64u));
        await Assert.That(culling.FirstFroxelSlotWord).IsEqualTo(FroxelLightLayout.RecordsWords(2 * Froxels + 1));
        var fog = Read<FogUniformsGpu>(backend, "PbrFogUniforms");
        await Assert.That((fog.Scattering.W, fog.VolumeRecords, fog.VolumeLists)).IsEqualTo((70f, 1u + 2 * Froxels, 1u));
        await Assert.That(pbr.Pipeline.Find<RayMarchFogFeature>()!.VolumeCount).IsEqualTo(70);
        await Assert.That(pbr.Pipeline.Find<FroxelFogFeature>()!.VolumeCount).IsEqualTo(0);
    }

    /// <summary>Tests lower the mask limit to make lists of a few slots: it is one limit for the lights, the decals and
    /// the fog volumes.</summary>
    [Test]
    public async Task a_lowered_mask_limit_lists_decals_and_fog_volumes_too()
    {
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16);
        pbr.Pipeline.Find<LightCullingFeature>()!.MaskedSlots = 2;
        pbr.RenderFrame(Scene(decals: 5, fogVolumes: 2));
        var cull = Read<LightCullUniformsGpu>(backend, "PbrLightCullUniforms");
        await Assert.That((cull.Decals.FirstListed, cull.FogVolumes.FirstListed, cull.FogVolumes.End, cull.Lists)).IsEqualTo((2u, 7u, 7u, 1u));
        await Assert.That(Read<Vector4>(backend, "PbrDecalUniforms").Z).IsEqualTo(1f);
        await Assert.That(Read<FogUniformsGpu>(backend, "PbrFogUniforms").VolumeLists).IsEqualTo(0u);
    }
}
