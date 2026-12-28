using System.Globalization;

namespace Paradise.Rendering.Pbr.Benchmarks;

/// <summary>What the shadow atlas kept and redrew in each measured frame (#523): local views keep their tiles until
/// something that reaches them changes, and <c>--shadow-redraw true</c> draws every view every frame instead, as
/// before. With <c>--passes true</c> each row's figures follow the table.</summary>
internal sealed class ShadowCacheReport
{
    private static readonly List<string> s_lines = [];

    private readonly ShadowFeature _shadows;
    private readonly List<ShadowCacheStatistics> _frames;

    public ShadowCacheReport(PbrRenderer pbr, Options options)
    {
        _shadows = pbr.Pipeline.Find<ShadowFeature>()!;
        _shadows.ForceRedraw = options.ShadowRedraw;
        _frames = new List<ShadowCacheStatistics>(options.Frames);
    }

    /// <summary>Takes the frame just rendered.</summary>
    public void Record() => _frames.Add(_shadows.CacheStatistics);

    /// <summary>Keeps the run's figures, under <paramref name="label"/>, for <see cref="Print"/>.</summary>
    public void Finish(string label)
    {
        if (_frames.Count == 0) return;
        var mode = _shadows.ForceRedraw ? "every view redrawn (--shadow-redraw true)" : "local views kept";
        s_lines.Add(string.Create(CultureInfo.InvariantCulture,
            $"{label}, {mode}: kept {Median(s => s.KeptViews)}, redrawn {Median(s => s.RedrawnViews)} "
            + $"(cascades {Median(s => s.Cascades)}, forced {Median(s => s.Forced)}, unkept {Median(s => s.Unkept)}, "
            + $"tile {Median(s => s.Tile)}, light {Median(s => s.Light)}, GPU-driven {Median(s => s.GpuDriven)}, "
            + $"churn {Median(s => s.Churn)}, deforming {Median(s => s.Deforming)}, casters {Median(s => s.Casters)}), "
            + $"{Median(s => s.RedrawnTexels) / 1048576.0:0.00} Mtexels redrawn; "
            + $"{_shadows.Views.Count} views of at most {_shadows.ViewLimit}, {_shadows.LightsWithoutShadow} lights without a shadow "
            + $"({_shadows.LightsPastViewLimit} past the view limit)"));
        s_lines.Add("  kept/redrawn each frame: " + string.Join(' ', _frames.Select(s =>
            string.Create(CultureInfo.InvariantCulture, $"{s.KeptViews}/{s.RedrawnViews}"))));
    }

    /// <summary>Prints every run's figures, medians over its measured frames, then forgets them.</summary>
    public static void Print()
    {
        if (s_lines.Count == 0) return;
        Console.WriteLine();
        Console.WriteLine("Shadow views per frame (#523), medians; each redrawn view counts under its first cause:");
        Console.WriteLine();
        foreach (var line in s_lines) Console.WriteLine(line);
        s_lines.Clear();
    }

    private long Median(Func<ShadowCacheStatistics, long> field)
    {
        var values = _frames.Select(field).Order().ToArray();
        return values[values.Length / 2];
    }
}
