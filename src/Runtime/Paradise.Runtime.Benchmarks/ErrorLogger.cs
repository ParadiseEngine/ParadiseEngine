using Microsoft.Extensions.Logging;

namespace Paradise.Runtime.Benchmarks;

/// <summary>Writes errors to standard error and drops everything else: the threaded host reports why it
/// stopped only through its logger, and the report's output stays free of the host's information logs.</summary>
internal sealed class ErrorLogger : ILogger
{
    public static readonly ErrorLogger Instance = new();

    private ErrorLogger() { }

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        if (!IsEnabled(logLevel)) return;
        Console.Error.WriteLine(formatter(state, exception));
        if (exception is not null) Console.Error.WriteLine(exception);
    }
}
