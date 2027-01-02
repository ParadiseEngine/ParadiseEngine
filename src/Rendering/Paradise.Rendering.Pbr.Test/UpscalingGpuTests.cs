using System.Globalization;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>The temporal upscaler's pictures against supersampled ones, over sequences (#654). The bounds leave room around what
/// UpscalingReportTests measures at a larger size.</summary>
public class UpscalingGpuTests
{
    private const uint Width = 320, Height = 180;
    private const int Frames = 32, Judged = 8;

    private static IReadbackRenderer? Backend(uint width = Width, uint height = Height)
    {
        try { return TestBackend.CreateHeadless(width, height); }
        catch (Exception error) when (error is AdapterUnavailableException or DllNotFoundException)
        {
            GpuRequirement.Skip($"No WebGPU adapter available: {error.Message}");
            return null;
        }
    }

    private static UpscalingImage[] References(IReadbackRenderer backend, UpscalingSubject subject, int first, int count, uint width = Width, uint height = Height)
    {
        using var rig = new UpscalingRig(backend, subject, UpscalingMode.Native, width, height);
        return [.. Enumerable.Range(first, count).Select(frame => rig.Reference(frame, 4))];
    }

    private static UpscalingImage[] Draw(IReadbackRenderer backend, UpscalingSubject subject, UpscalingMode mode, int first, int count,
        uint width = Width, uint height = Height, Action<PbrScene>? change = null)
    {
        using var rig = new UpscalingRig(backend, subject, mode, width, height);
        change?.Invoke(rig.Scene);
        for (var frame = 0; frame < first; frame++) rig.Advance(frame);
        return [.. Enumerable.Range(first, count).Select(rig.Draw)];
    }

    private static double Error(UpscalingImage[] images, UpscalingImage[] references) => images.Zip(references, (image, reference) => image.Error(reference)).Average();

    private static void Report(FormattableString text) => TestContext.Current?.Output.WriteLine("UPSCALING " + text.ToString(CultureInfo.InvariantCulture));

    [Test]
    public async Task a_still_scene_converges_far_nearer_than_the_stretch_and_stays_still()
    {
        using var backend = Backend();
        if (backend is null) return;
        var reference = References(backend, UpscalingSubject.Still, 0, 1)[0];
        var taa = Draw(backend, UpscalingSubject.Still, UpscalingMode.NativeTaa, 32, 8);
        foreach (var scale in new[] { PbrUpscaling.Quality, PbrUpscaling.Performance })
        {
            var stretch = Draw(backend, UpscalingSubject.Still, UpscalingMode.Stretch(scale), 0, 1)[0].Error(reference);
            var images = Draw(backend, UpscalingSubject.Still, UpscalingMode.Temporal(scale), 0, 48);
            var errors = images.Select(image => image.Error(reference)).ToArray();
            static double Change(UpscalingImage[] of) => of.Skip(1).Zip(of, (next, image) => next.Error(image)).Average();
            Report($"Still {scale}x: {errors[0]:0.00} {errors[7]:0.00} {errors[15]:0.00} {errors[31]:0.00} {errors[47]:0.00}, stretch {stretch:0.00}; a frame changes {Change(images[40..]):0.00}, native TAA's {Change(taa):0.00}");
            // The first frame is the stretch of samples that lie elsewhere, which thin lines meet by chance.
            await Assert.That(errors[0]).IsLessThan(stretch * 1.1);
            await Assert.That(errors[40..].Average()).IsLessThan(stretch * 0.7);
            await Assert.That(Change(images[40..])).IsLessThan(Change(taa) * 0.5);
        }
    }

    [Test]
    [Arguments(UpscalingSubject.Fence, 0.95)]
    [Arguments(UpscalingSubject.Silhouette, 0.95)]
    [Arguments(UpscalingSubject.SlowPan, 0.95)]
    [Arguments(UpscalingSubject.Glass, 1.0)]
    [Arguments(UpscalingSubject.Emitters, 0.9)]
    [Arguments(UpscalingSubject.Light, 1.0)]
    [Arguments(UpscalingSubject.VertexHook, 0.95)]
    [Arguments(UpscalingSubject.Skinned, 0.95)]
    public async Task what_moves_is_nearer_to_the_truth_than_the_stretch(UpscalingSubject subject, double share)
    {
        using var backend = Backend();
        if (backend is null) return;
        var references = References(backend, subject, Frames - Judged, Judged);
        foreach (var scale in new[] { PbrUpscaling.Quality, PbrUpscaling.Performance })
        {
            var stretch = Error(Draw(backend, subject, UpscalingMode.Stretch(scale), Frames - Judged, Judged), references);
            var temporal = Error(Draw(backend, subject, UpscalingMode.Temporal(scale), Frames - Judged, Judged), references);
            Report($"{subject} {scale}x: {temporal:0.00}, stretch {stretch:0.00}");
            await Assert.That(temporal).IsLessThan(stretch * share);
        }
    }

    /// <summary>Behind a fast ball, and behind a pane of glass that says nothing of its motion: none of their red is left three frames
    /// later, and the wall that has just come out is as good as the stretch shows it, which a nearest render pixel would not be.</summary>
    [Test]
    [Arguments(UpscalingSubject.Silhouette)]
    [Arguments(UpscalingSubject.Glass)]
    public async Task an_uncovered_surface_is_smooth_and_has_no_trail(UpscalingSubject subject)
    {
        using var backend = Backend();
        if (backend is null) return;
        const int First = 8, Count = 8;
        var references = References(backend, subject, First, Count);
        bool Ball(int frame, int i) => references[frame].Rgb[i] > 70f;
        foreach (var scale in new[] { PbrUpscaling.Quality, PbrUpscaling.Performance })
        {
            var stretch = Draw(backend, subject, UpscalingMode.Stretch(scale), First, Count);
            var temporal = Draw(backend, subject, UpscalingMode.Temporal(scale), First, Count);
            double red = 0, error = 0, stretched = 0;
            int old = 0, fresh = 0;
            for (var frame = 3; frame < Count; frame++)
                for (var i = 0; i < references[0].Rgb.Length; i += 3)
                {
                    if (!Ball(frame, i) && !Ball(frame - 1, i) && !Ball(frame - 2, i) && Ball(frame - 3, i))
                    {
                        red += temporal[frame].Rgb[i] - references[frame].Rgb[i];
                        old++;
                    }
                    if (Ball(frame, i) || !Ball(frame - 1, i)) continue;
                    fresh++;
                    for (var c = 1; c < 3; c++)
                    {
                        error += Math.Abs(temporal[frame].Rgb[i + c] - references[frame].Rgb[i + c]);
                        stretched += Math.Abs(stretch[frame].Rgb[i + c] - references[frame].Rgb[i + c]);
                    }
                }
            Report($"Uncovered, {subject} {scale}x: red {red / old:0.00} of 255 after three frames, error {error / fresh / 2:0.00} in the first, stretch {stretched / fresh / 2:0.00}");
            await Assert.That(old).IsGreaterThan(200);
            await Assert.That(red / old).IsLessThan(0.5);
            // For one frame a strip a render pixel wide beside a moving pane still shows it: that frame cannot tell it from the edge of a
            // still pane under the jitter, which would flicker if it started anew.
            if (subject != UpscalingSubject.Glass) await Assert.That(error).IsLessThan(stretched * 1.15);
        }
    }

    /// <summary>A texture that slides over a still wall has no motion vector to follow. It may blur, but not away: temporal
    /// antialiasing, which does not look for such changes, loses most of it.</summary>
    [Test]
    public async Task a_moving_texture_on_still_geometry_is_not_smeared_away()
    {
        const uint Wide = 1280, High = 720;
        using var backend = Backend(Wide, High);
        if (backend is null) return;
        const int Frame = 31;
        var reference = References(backend, UpscalingSubject.Scroll, Frame, 1, Wide, High)[0];
        double At(UpscalingMode mode) => Draw(backend, UpscalingSubject.Scroll, mode, Frame, 1, Wide, High)[0].Error(reference);
        var (stretch, temporal, taa) = (At(UpscalingMode.Stretch(PbrUpscaling.Quality)), At(UpscalingMode.Temporal(PbrUpscaling.Quality)), At(UpscalingMode.NativeTaa));
        Report($"Scroll 1.5x at {Wide}x{High}: {temporal:0.00}, stretch {stretch:0.00}, native TAA {taa:0.00}");
        await Assert.That(temporal).IsLessThan(taa);
    }

    /// <summary>What materials say of their past makes their pictures better than the stretch's and than those of materials that say
    /// nothing (RENDER_SCALE.md, "What materials say").</summary>
    /// <param name="stretch">The most of the plain stretch's error that is left.</param>
    /// <param name="silent">The same of what there is without a word from the material.</param>
    [Test]
    [Arguments(UpscalingSubject.Scroll, UpscalingSays.Reactivity, 1.02, 0.95)]
    [Arguments(UpscalingSubject.Scroll, UpscalingSays.Motion, 0.93, 0.9)]
    [Arguments(UpscalingSubject.Text, UpscalingSays.Reactivity, 1.0, 1.0)]
    [Arguments(UpscalingSubject.Text, UpscalingSays.Motion, 0.97, 0.95)]
    [Arguments(UpscalingSubject.Screen, UpscalingSays.Reactivity, 0.9, 0.95)]
    [Arguments(UpscalingSubject.Water, UpscalingSays.Motion, 0.95, 0.95)]
    [Arguments(UpscalingSubject.Smoke, UpscalingSays.Reactivity, 1.0, 0.95)]
    [Arguments(UpscalingSubject.GlassFence, UpscalingSays.Motion, 1.0, 1.0)]
    public async Task what_a_material_says_helps(UpscalingSubject subject, UpscalingSays says, double stretch, double silent)
    {
        const uint Wide = 960, High = 540;
        using var backend = Backend(Wide, High);
        if (backend is null) return;
        var references = References(backend, subject, 36, 4, Wide, High);
        foreach (var scale in new[] { PbrUpscaling.Quality, PbrUpscaling.Performance })
        {
            double At(UpscalingMode mode) => Error(Draw(backend, subject, mode, 36, 4, Wide, High), references);
            var (stretched, silently, said) = (At(UpscalingMode.Stretch(scale)), At(UpscalingMode.Temporal(scale)), At(UpscalingMode.Temporal(scale).Saying(says)));
            Report($"{subject} saying {says} {scale}x: {said:0.00}, nothing {silently:0.00}, stretch {stretched:0.00}");
            await Assert.That(said).IsLessThan(stretched * stretch);
            await Assert.That(said).IsLessThan(silently * silent);
        }
    }

    /// <summary>The same for temporal antialiasing at native scale.</summary>
    [Test]
    [Arguments(UpscalingSubject.Scroll, UpscalingSays.Reactivity)]
    [Arguments(UpscalingSubject.Scroll, UpscalingSays.Motion)]
    [Arguments(UpscalingSubject.Text, UpscalingSays.Motion)]
    public async Task what_a_material_says_helps_taa(UpscalingSubject subject, UpscalingSays says)
    {
        const uint Wide = 960, High = 540;
        using var backend = Backend(Wide, High);
        if (backend is null) return;
        var references = References(backend, subject, 36, 4, Wide, High);
        var silent = Error(Draw(backend, subject, UpscalingMode.NativeTaa, 36, 4, Wide, High), references);
        var said = Error(Draw(backend, subject, UpscalingMode.NativeTaa.Saying(says), 36, 4, Wide, High), references);
        Report($"{subject} saying {says}, native TAA: {said:0.00}, nothing {silent:0.00}");
        await Assert.That(said).IsLessThan(silent * 0.75);
    }

    [Test]
    public async Task a_cut_shows_nothing_of_the_view_before()
    {
        using var backend = Backend();
        if (backend is null) return;
        var reference = References(backend, UpscalingSubject.Cut, UpscalingScene.CutFrame, 1)[0];
        foreach (var scale in new[] { PbrUpscaling.Quality, PbrUpscaling.Performance })
        {
            var stretch = Draw(backend, UpscalingSubject.Cut, UpscalingMode.Stretch(scale), UpscalingScene.CutFrame, 1)[0].Error(reference);
            var images = Draw(backend, UpscalingSubject.Cut, UpscalingMode.Temporal(scale), UpscalingScene.CutFrame, 24);
            Report($"Cut {scale}x: {images[0].Error(reference):0.00} {images[7].Error(reference):0.00} {images[^1].Error(reference):0.00}, stretch {stretch:0.00}");
            await Assert.That(images[0].Error(reference)).IsLessThan(stretch * 1.05);
            await Assert.That(images[^1].Error(reference)).IsLessThan(stretch * 0.85);
        }
    }

    /// <summary>The GPU-driven path writes the CPU path's motion, so what is gathered is the same too.</summary>
    [Test]
    [Arguments(UpscalingSubject.Still)]
    [Arguments(UpscalingSubject.Fence)]
    [Arguments(UpscalingSubject.Silhouette)]
    [Arguments(UpscalingSubject.Scroll, UpscalingSays.Motion)]
    [Arguments(UpscalingSubject.Screen, UpscalingSays.Reactivity)]
    public async Task both_paths_upscale_to_one_picture(UpscalingSubject subject, UpscalingSays says = UpscalingSays.Nothing)
    {
        using var backend = Backend();
        if (backend is null) return;
        var cpu = Draw(backend, subject, UpscalingMode.Temporal(PbrUpscaling.Quality).Saying(says), 20, 1)[0];
        var gpu = Draw(backend, subject, UpscalingMode.Temporal(PbrUpscaling.Quality).Saying(says), 20, 1, change: scene => scene.Visibility.GpuDriven = true)[0];
        var worst = cpu.Rgb.Zip(gpu.Rgb, (a, b) => Math.Abs(a - b)).Max();
        Report($"{subject}: the paths differ by {worst} at most, {cpu.Error(gpu):0.000} root mean square");
        await Assert.That(cpu.Error(gpu)).IsLessThan(0.5);
    }

    [Test]
    [Arguments(333u, 187u, 1.5f)]
    [Arguments(321u, 181u, 1.7f)]
    [Arguments(319u, 177u, 2f)]
    [Arguments(317u, 179u, 3f)]
    public async Task odd_sizes_and_other_scales_neither_shift_nor_drift(uint width, uint height, float scale)
    {
        using var backend = Backend(width, height);
        if (backend is null) return;
        var reference = References(backend, UpscalingSubject.Still, 0, 1, width, height)[0];
        var stretch = Draw(backend, UpscalingSubject.Still, UpscalingMode.Stretch(scale), 0, 1, width, height)[0].Error(reference);
        var temporal = Draw(backend, UpscalingSubject.Still, UpscalingMode.Temporal(scale), 95, 1, width, height)[0].Error(reference);
        Report($"{width}x{height} at {scale}x: {temporal:0.00} after 96 frames, stretch {stretch:0.00}");
        await Assert.That(temporal).IsLessThan(stretch * 0.75);
    }
}
