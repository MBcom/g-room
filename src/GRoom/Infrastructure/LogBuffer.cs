using System.Collections.Concurrent;

namespace GRoom.Infrastructure;

public sealed record LogEntry(DateTimeOffset Time, string Level, string Category, string Message);

/// <summary>Ring buffer of recent log lines, readable in the admin portal without SSH access to the room PC.</summary>
public sealed class LogBuffer
{
    private readonly ConcurrentQueue<LogEntry> _q = new();
    private const int Max = 1000;

    public void Add(LogEntry e)
    {
        _q.Enqueue(e);
        while (_q.Count > Max && _q.TryDequeue(out _)) { }
    }

    public IReadOnlyList<LogEntry> Snapshot(int take = 300) => _q.Reverse().Take(take).ToList();
}

public sealed class LogBufferProvider(LogBuffer buffer) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new L(buffer, categoryName.Split('.').Last());
    public void Dispose() { }

    private sealed class L(LogBuffer b, string cat) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> fmt)
        {
            if (!IsEnabled(level)) return;
            var msg = fmt(state, ex) + (ex != null ? " | " + ex.Message : "");
            b.Add(new LogEntry(DateTimeOffset.Now, level.ToString(), cat, msg));
        }
    }
}
