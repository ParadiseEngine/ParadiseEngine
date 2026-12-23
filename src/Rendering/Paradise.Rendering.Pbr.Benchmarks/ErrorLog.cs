using Microsoft.Extensions.Logging;

/// <summary>Prints what a backend warns of to standard error, beside the tables: a frame the device refused is drawn
/// blank and timed at nothing, which reads as a fast one.</summary>
internal sealed class ErrorLog : ILogger
{
    public static readonly ErrorLog Instance = new();

    private readonly HashSet<string> _printed = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        var message = $"{logLevel}: {formatter(state, exception)}";
        // Once each: a refused pass is refused again every frame.
        lock (_printed)
            if (_printed.Add(message)) Console.Error.WriteLine(message);
    }
}
