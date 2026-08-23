using Microsoft.Extensions.Logging;

namespace LocalCodingIntelligence;

/// <summary>
/// Minimal rolling file logger under the app-data folder. No telemetry leaves the machine.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _path;
    private readonly object _lock = new();

    public FileLoggerProvider()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LocalCodingIntelligence", "logs");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, $"app-{DateTime.Now:yyyyMMdd}.log");
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(categoryName, _path, _lock);

    public void Dispose() { }

    private sealed class FileLogger : ILogger
    {
        private readonly string _category;
        private readonly string _path;
        private readonly object _lock;

        public FileLogger(string category, string path, object lockObj)
        {
            _category = category;
            _path = path;
            _lock = lockObj;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var line = $"{DateTime.Now:HH:mm:ss} [{logLevel}] {_category}: {formatter(state, exception)}";
            if (exception is not null) line += Environment.NewLine + exception;
            try
            {
                lock (_lock) File.AppendAllText(_path, line + Environment.NewLine);
            }
            catch { /* ignore logging failures */ }
        }
    }
}
