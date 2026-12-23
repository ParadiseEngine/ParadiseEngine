using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>How many lights a frame shades (#553): the host's budget, what is past it counted and logged, and tables
/// that follow the lights frames hold.</summary>
public class LightBudgetTests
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

    private static PbrScene Scene(int lights)
    {
        var scene = new PbrScene
        {
            Camera = new PbrCamera
            {
                View = System.Numerics.Matrix4x4.Identity,
                Projection = PbrMath.Perspective(1f, 1f, 0.1f, 100f),
            },
        };
        for (var i = 0; i < lights; i++) scene.Lights.Add(new PbrLight { Type = PbrLightType.Point, Range = 1f });
        return scene;
    }

    [Test]
    public async Task lights_past_the_budget_are_counted_and_logged_once_until_they_fit_again()
    {
        var log = new Capture();
        var backend = new ResourceTrackingRenderer();
        using var pbr = new PbrRenderer(backend, new FeatureSwitches(), 16, 16, logger: log);
        var uniforms = backend.Buffers.Single(entry => entry.Value.Name == "PbrFrameUniforms").Key;
        int Shaded() => (int)MemoryMarshal.Read<FrameUniformsGpu>(backend.BufferData[uniforms]).AmbientEquator.W;
        var scene = Scene(PbrRenderer.DefaultLightBudget + 44);

        pbr.RenderFrame(scene);
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LightBudget).IsEqualTo(256);
        await Assert.That(pbr.LastDroppedLights).IsEqualTo(44);
        await Assert.That(Shaded()).IsEqualTo(256);
        await Assert.That(log.Warnings.Count).IsEqualTo(1);
        await Assert.That(log.Warnings[0]).Contains("300 lights").And.Contains("budget is 256").And.Contains("last 44");

        pbr.LightBudget = FrameUniformsGpu.MaxSceneLights;
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastDroppedLights).IsEqualTo(0);
        await Assert.That(Shaded()).IsEqualTo(300);

        pbr.LightBudget = 10;
        pbr.RenderFrame(scene);
        await Assert.That(pbr.LastDroppedLights).IsEqualTo(290);
        await Assert.That(Shaded()).IsEqualTo(10);
        await Assert.That(log.Warnings.Count).IsEqualTo(2);
    }

    [Test]
    [Arguments(0)]
    [Arguments(-1)]
    [Arguments(FrameUniformsGpu.MaxSceneLights + 1)]
    public async Task a_budget_no_frame_can_hold_is_refused(int budget)
    {
        using var pbr = new PbrRenderer(new ResourceTrackingRenderer(), new FeatureSwitches(), 16, 16);
        await Assert.That(() => pbr.LightBudget = budget).Throws<ArgumentOutOfRangeException>();
        await Assert.That(pbr.LightBudget).IsEqualTo(PbrRenderer.DefaultLightBudget);
    }

    /// <summary>The budget reserves nothing: the binning tables grow when a frame needs more, and then stay.</summary>
    [Test]
    public async Task tables_grow_with_the_lights_a_frame_holds_and_not_with_the_budget()
    {
        using var pbr = new PbrRenderer(new ResourceTrackingRenderer(), new FeatureSwitches(), 16, 16) { LightBudget = FrameUniformsGpu.MaxSceneLights };
        var culling = pbr.Pipeline.Find<LightCullingFeature>()!;
        pbr.RenderFrame(Scene(64));
        await Assert.That(culling.LightCapacity).IsEqualTo(64);
        pbr.RenderFrame(Scene(65));
        await Assert.That(culling.LightCapacity).IsEqualTo(128);
        await Assert.That(culling.LightsForTest.Length).IsEqualTo(65);
        pbr.RenderFrame(Scene(FrameUniformsGpu.MaxSceneLights));
        await Assert.That(culling.LightCapacity).IsEqualTo(FrameUniformsGpu.MaxSceneLights);
        pbr.RenderFrame(Scene(3));
        await Assert.That(culling.LightCapacity).IsEqualTo(FrameUniformsGpu.MaxSceneLights);
        await Assert.That(culling.LightsForTest.Length).IsEqualTo(3);
    }
}
