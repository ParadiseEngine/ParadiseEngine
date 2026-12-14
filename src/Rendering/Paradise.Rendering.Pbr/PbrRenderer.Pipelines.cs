using Microsoft.Extensions.Logging;

namespace Paradise.Rendering.Pbr;

/// <summary>The pipelines one <see cref="PbrRenderer.RenderFrame"/> made its backend build.</summary>
/// <param name="Pipelines">What the backend built during the frame; the records are in its
/// <see cref="IRenderer.PipelineCreations"/> while that is recording.</param>
/// <param name="Late">Whether the frame came after the renderer's first submitted frame: what it built was needed
/// first in the middle of play, not at start-up.</param>
public readonly record struct PbrFramePipelines(PipelineCreationRange Pipelines, bool Late);

public sealed partial class PbrRenderer
{
    private PipelineCreationMark _startupMark;
    private bool _started;
    private long _submittedFrames;

    /// <summary>The pipelines the backend built from this renderer's creation until its first submitted frame ended.</summary>
    /// <remarks>Empty until a frame is submitted, and on a backend that does not report pipelines
    /// (<see cref="IRenderer.PipelineCreations"/> null). Everything built later is late (<see cref="LastFramePipelines"/>).</remarks>
    public PipelineCreationRange StartupPipelines { get; private set; }

    /// <summary>The pipelines the backend built during the last <see cref="RenderFrame"/>, and whether that frame was
    /// past start-up.</summary>
    /// <remarks>Most features build their pipelines when they are first needed, so a frame that brings in new content or
    /// turns on a feature builds them inside it. Late frames that build any are logged at debug level.</remarks>
    public PbrFramePipelines LastFramePipelines { get; private set; }

    private void BeginStartupReport() => _startupMark = _renderer.PipelineCreations?.Mark() ?? default;

    private void ReportFramePipelines(in PipelineCreationMark frame, bool submitted)
    {
        if (_renderer.PipelineCreations is not { } log) return;
        var built = log.Since(frame);
        LastFramePipelines = new PbrFramePipelines(built, _started);
        if (_started && built.Count > 0 && _log.IsEnabled(LogLevel.Debug))
            LogLatePipelines(_log, _submittedFrames, built.Count, built.Duration.TotalMilliseconds);
        if (!submitted) return;
        _submittedFrames++;
        if (_started) return;
        _started = true;
        StartupPipelines = log.Since(_startupMark);
    }

    [LoggerMessage(EventId = 91, Level = LogLevel.Debug, Message = "Frame {Frame} built {Count} pipelines after start-up, in {Milliseconds} ms")]
    private static partial void LogLatePipelines(ILogger logger, long frame, int count, double milliseconds);
}
