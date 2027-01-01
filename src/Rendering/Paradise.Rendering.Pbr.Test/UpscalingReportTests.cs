using System.Globalization;
using System.Numerics;
using Paradise.Rendering.WebGPU;

namespace Paradise.Rendering.Pbr.Test;

/// <summary>Prints what RENDER_SCALE.md states about the temporal upscaler and saves its pictures, where
/// <c>PARADISE_UPSCALING_REPORT</c> names a directory (#654).</summary>
public class UpscalingReportTests
{
    private const uint Width = 640, Height = 360;

    [Test]
    public async Task report()
    {
        if (Environment.GetEnvironmentVariable("PARADISE_UPSCALING_REPORT") is not { Length: > 0 } directory) return;
        using var backend = TestBackend.CreateHeadless(Width, Height);
        var lines = new List<string> { TestBackend.Describe(backend) };
        var subjects = Environment.GetEnvironmentVariable("SUBJECTS") is { Length: > 0 } names ? names.Split(',').Select(Enum.Parse<UpscalingSubject>).ToArray() : Enum.GetValues<UpscalingSubject>();
        foreach (var subject in subjects)
        {
            var frames = subject == UpscalingSubject.Still ? 128 : 64;
            var references = new UpscalingImage[frames];
            using (var reference = new UpscalingRig(backend, subject, UpscalingMode.Native, Width, Height))
                for (var f = 0; f < frames; f++) references[f] = f > 0 && subject == UpscalingSubject.Still ? references[0] : reference.Reference(f, subject == UpscalingSubject.Still ? 12 : 5);
            references[^1].Save(Path.Combine(directory, $"{subject}-reference.png"));
            var modes = new List<UpscalingMode> { UpscalingMode.Native, UpscalingMode.NativeTaa };
            foreach (var scale in new[] { 1.5f, 2f })
            {
                modes.Add(UpscalingMode.Stretch(scale));
                modes.Add(UpscalingMode.Temporal(scale));
            }
            foreach (var mode in modes)
            {
                var name = mode.Name;
                using var rig = new UpscalingRig(backend, subject, mode, Width, Height);
                var images = Enumerable.Range(0, frames).Select(rig.Draw).ToArray();
                var errors = images.Select((image, f) => image.Error(references[f])).ToArray();
                images[^1].Save(Path.Combine(directory, $"{subject}-{name}.png"));
                var line = string.Create(CultureInfo.InvariantCulture, $"{subject,-10} {name,-14} err@1,4,8,16,32,64: {string.Join(' ', new[] { 1, 4, 8, 16, 32, 64 }.Select(f => errors[f - 1].ToString("0.00", CultureInfo.InvariantCulture)))} | last32 {errors[^32..].Average():0.00}");
                line += string.Create(CultureInfo.InvariantCulture, $" | flicker {Flicker(images, references):0.00}");
                line += string.Create(CultureInfo.InvariantCulture, $" | detail {Detail(images) / Detail(references):0.00}");
                if (subject == UpscalingSubject.Silhouette) line += " | " + Trail(images, references);
                lines.Add(line);
            }
        }
        Directory.CreateDirectory(directory);
        File.WriteAllLines(Path.Combine(directory, "report.txt"), lines);
        await Assert.That(lines.Count).IsGreaterThan(1);
    }

    /// <summary>How much a pixel's error changes from one frame to the next, root mean square, over the last 32 frames: what the picture
    /// does beyond what the scene does.</summary>
    private static double Flicker(UpscalingImage[] images, UpscalingImage[] references)
    {
        double squares = 0;
        long count = 0;
        for (var f = images.Length - 32; f < images.Length; f++)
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
        foreach (var image in images[^32..])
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
        var text = "red after 1,2,3,4,6,8,12:";
        foreach (var age in new[] { 1, 2, 3, 4, 6, 8, 12 })
        {
            double red = 0;
            long count = 0;
            for (var f = 20; f < 44; f++)
                for (var i = 0; i < images[f].Rgb.Length; i += 3)
                {
                    if (references[f - age].Rgb[i] < 250 || references[f - age].Rgb[i + 1] > 90) continue;
                    var free = true;
                    for (var k = 0; k < age && free; k++) free = references[f - k].Rgb[i] < 60;
                    if (!free) continue;
                    red += images[f].Rgb[i] - references[f].Rgb[i];
                    count++;
                }
            text += string.Create(CultureInfo.InvariantCulture, $" {(count == 0 ? double.NaN : red / count):0.0}");
        }
        return text;
    }
}
