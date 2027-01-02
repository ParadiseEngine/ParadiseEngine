using System.Globalization;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Measures what RENDER_SCALE.md states about the temporal upscaler and saves its pictures (#654).</summary>
/// <remarks>Both tests do nothing unless <c>PARADISE_UPSCALING_REPORT</c> names a directory. <c>PARADISE_UPSCALING_SUBJECTS</c> chooses
/// subjects by name, a few at a time at 3840x2160, where one run of all of them ran out of memory, and <c>PARADISE_UPSCALING_FRAMES=1</c> saves every frame of a sequence.</remarks>
public class UpscalingReportTests
{
    private static readonly int[] s_moments = [1, 4, 8, 16, 32, 64];

    private static string? Directory => Environment.GetEnvironmentVariable("PARADISE_UPSCALING_REPORT") is { Length: > 0 } directory ? directory : null;

    private static UpscalingSubject[] Subjects => Environment.GetEnvironmentVariable("PARADISE_UPSCALING_SUBJECTS") is { Length: > 0 } names
        ? [.. names.Split(',').Select(Enum.Parse<UpscalingSubject>)] : Enum.GetValues<UpscalingSubject>();

    private static UpscalingMode[] Modes(UpscalingSubject subject)
    {
        UpscalingMode[] modes =
        [
            UpscalingMode.Native, UpscalingMode.NativeTaa, UpscalingMode.Stretch(PbrUpscaling.Quality), UpscalingMode.Temporal(PbrUpscaling.Quality),
            UpscalingMode.Stretch(PbrUpscaling.Performance), UpscalingMode.Temporal(PbrUpscaling.Performance),
        ];
        if (!UpscalingScene.HasSay(subject)) return modes;
        UpscalingSays[] says = subject is not (UpscalingSubject.Screen or UpscalingSubject.Smoke or UpscalingSubject.Flicker)
            ? [UpscalingSays.Reactivity, UpscalingSays.Motion] : [UpscalingSays.Reactivity];
        return [.. modes.SelectMany(mode => mode.Filter == PbrUpscalingFilter.Temporal && (mode.Taa || mode.Scale > 1f) ? [mode, .. says.Select(mode.Saying)] : new[] { mode })];
    }

    private static string Number(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>64 frames of each subject at 640x360: the error against a supersampled picture of each frame, flicker, detail and trails.</summary>
    [Test]
    public async Task sequences()
    {
        if (Directory is not { } directory) return;
        const uint Width = 640, Height = 360;
        const int Frames = 64;
        using var backend = TestBackend.CreateHeadless(Width, Height);
        var every = Environment.GetEnvironmentVariable("PARADISE_UPSCALING_FRAMES") == "1";
        var lines = new List<string> { TestBackend.Describe(backend) };
        foreach (var subject in Subjects)
        {
            var still = subject == UpscalingSubject.Still;
            var references = new UpscalingImage[Frames];
            using (var rig = new UpscalingRig(backend, subject, UpscalingMode.Native, Width, Height))
                for (var f = 0; f < Frames; f++) references[f] = still && f > 0 ? references[0] : rig.Reference(f, still ? 12 : 5);
            Save(directory, subject, "reference", references, every);
            UpscalingImage? settled = null;
            foreach (var mode in Modes(subject))
            {
                using var rig = new UpscalingRig(backend, subject, mode, Width, Height);
                var images = Enumerable.Range(0, Frames).Select(rig.Draw).ToArray();
                Save(directory, subject, mode.Name, images, every);
                var errors = images.Select((image, f) => image.Error(references[f])).ToArray();
                var line = $"{subject,-10} {mode.Name,-13} error after {string.Join('/', s_moments)}: {string.Join(' ', s_moments.Select(f => Number(errors[f - 1])))}"
                    + $" | last 32 {Number(errors[^32..].Average())} | flicker {Number(Flicker(images, references))} | detail {Number(Detail(images) / Detail(references))}";
                if (subject == UpscalingSubject.Silhouette) line += " | " + Trail(images, references);
                if (still && mode == UpscalingMode.NativeTaa) settled = Mean(images[^8..]);
                if (still && settled is not null)
                    line += $" | against native TAA's mean picture: {string.Join(' ', s_moments.Select(f => Number(images[f - 1].Error(settled))))}";
                lines.Add(line);
            }
        }
        File.WriteAllLines(Path.Combine(directory, "sequences.txt"), lines);
        await Assert.That(lines.Count).IsGreaterThan(1);
    }

    /// <summary>The 37th to 40th frames of each subject at a display's sizes: their mean error and how it changes from one to the next, and
    /// the last one's picture. <c>PARADISE_UPSCALING_HEIGHT</c> chooses one size.</summary>
    [Test]
    [Arguments(1920u, 1080u)]
    [Arguments(3840u, 2160u)]
    public async Task stills(uint width, uint height)
    {
        if (Directory is not { } directory) return;
        if (Environment.GetEnvironmentVariable("PARADISE_UPSCALING_HEIGHT") is { Length: > 0 } only && only != height.ToString(CultureInfo.InvariantCulture)) return;
        const int First = 36, Judged = 4;
        var lines = new List<string>();
        UpscalingImage Buffer() => new(width, height, new float[width * height * 3]);
        // A picture is a hundred megabytes at 3840x2160 and the process may hold few: two are read into in turn, and the references are kept
        // in sixteen bits a channel. Each mode has a device of its own, whose textures go with it.
        var (image, before, reference, referenceBefore) = (Buffer(), Buffer(), Buffer(), Buffer());
        var references = new ushort[Judged][];
        foreach (var subject in Subjects)
        {
            using (var backend = TestBackend.CreateHeadless(width, height))
            using (var rig = new UpscalingRig(backend, subject, UpscalingMode.Native, width, height))
            {
                if (lines.Count == 0) lines.Add(TestBackend.Describe(backend));
                for (var f = 0; f < Judged; f++)
                {
                    references[f] = f > 0 && subject == UpscalingSubject.Still ? references[0] : Array.ConvertAll(rig.Reference(First + f, 5).Rgb, static v => (ushort)(v * 256f + 0.5f));
                    GC.Collect();
                }
            }
            Unpack(references[^1], reference);
            reference.Save(Path.Combine(directory, $"{subject}-{height}p-reference.png"));
            var sharpness = Detail([reference]);
            foreach (var mode in Modes(subject))
            {
                using var backend = TestBackend.CreateHeadless(width, height);
                using var rig = new UpscalingRig(backend, subject, mode, width, height);
                for (var f = 0; f < First; f++) rig.Advance(f);
                double error = 0, changes = 0;
                for (var f = 0; f < Judged; f++)
                {
                    (image, before, reference, referenceBefore) = (before, image, referenceBefore, reference);
                    rig.Draw(First + f, image);
                    Unpack(references[f], reference);
                    error += image.Error(reference) / Judged;
                    if (f == 0) continue;
                    var change = Flicker([before, image], [referenceBefore, reference]);
                    changes += change * change / (Judged - 1);
                }
                image.Save(Path.Combine(directory, $"{subject}-{height}p-{mode.Name}.png"));
                lines.Add($"{subject,-10} {height}p {mode.Name,-24} error {Number(error)} | flicker {Number(Math.Sqrt(changes))} | detail {Number(Detail([image]) / sharpness)}");
                GC.Collect();
            }
        }
        File.WriteAllLines(Path.Combine(directory, $"stills-{height}p.txt"), lines);
        await Assert.That(lines.Count).IsGreaterThan(1);
    }

    private static void Unpack(ushort[] from, UpscalingImage into)
    {
        for (var i = 0; i < from.Length; i++) into.Rgb[i] = from[i] / 256f;
    }

    private static void Save(string directory, UpscalingSubject subject, string name, UpscalingImage[] images, bool every)
    {
        images[^1].Save(Path.Combine(directory, $"{subject}-{name}.png"));
        for (var f = 0; every && f < images.Length; f++) images[f].Save(Path.Combine(directory, "frames", $"{subject}-{name}-{f:00}.png"));
    }

    private static UpscalingImage Mean(UpscalingImage[] images)
    {
        var sum = new float[images[0].Rgb.Length];
        foreach (var image in images)
            for (var i = 0; i < sum.Length; i++) sum[i] += image.Rgb[i] / images.Length;
        return images[0] with { Rgb = sum };
    }

    /// <summary>How much a pixel's error changes from one frame to the next, root mean square, over the last 32 frames or those there are: what the picture
    /// does beyond what the scene does.</summary>
    private static double Flicker(UpscalingImage[] images, UpscalingImage[] references)
    {
        double squares = 0;
        long count = 0;
        for (var f = Math.Max(images.Length - 32, 1); f < images.Length; f++)
            for (var i = 0; i < images[f].Rgb.Length; i++, count++)
            {
                var change = images[f].Rgb[i] - references[f].Rgb[i] - (images[f - 1].Rgb[i] - references[f - 1].Rgb[i]);
                squares += change * (double)change;
            }
        return Math.Sqrt(squares / count);
    }

    /// <summary>How much neighbouring pixels differ, over the last 32 frames: less than the reference's where detail is lost.</summary>
    private static double Detail(UpscalingImage[] images)
    {
        double sum = 0;
        foreach (var image in images[^Math.Min(32, images.Length)..])
            for (var i = 0; i < image.Rgb.Length - 3; i++)
            {
                double step = image.Rgb[i + 3] - image.Rgb[i];
                sum += step * step;
            }
        return Math.Sqrt(sum);
    }

    /// <summary>The red too much, of 255, where the ball was fully a number of frames ago and is not at all now.</summary>
    private static string Trail(UpscalingImage[] images, UpscalingImage[] references)
    {
        int[] ages = [1, 2, 3, 4, 6, 8, 12];
        var red = new List<string>();
        foreach (var age in ages)
        {
            double sum = 0;
            long count = 0;
            for (var f = 20; f < 44; f++)
                for (var i = 0; i < images[f].Rgb.Length; i += 3)
                {
                    if (references[f - age].Rgb[i] < 250 || references[f - age].Rgb[i + 1] > 90) continue;
                    var free = true;
                    for (var k = 0; k < age && free; k++) free = references[f - k].Rgb[i] < 60;
                    if (!free) continue;
                    sum += images[f].Rgb[i] - references[f].Rgb[i];
                    count++;
                }
            red.Add(Number(sum / count));
        }
        return $"red {string.Join('/', ages)} frames behind: {string.Join(' ', red)}";
    }
}
