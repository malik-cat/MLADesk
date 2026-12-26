using Microsoft.Extensions.Logging;

namespace MLADesk.Client.Services;

/// <summary>
/// Routes SIPSorcery warnings and errors into the MLADesk log file. Debug/trace
/// messages are intentionally dropped to keep the log readable during video streaming.
/// </summary>
public sealed class SipsorceryLoggerFactory : ILoggerFactory
{
    public ILogger CreateLogger(string categoryName) => new SipsorceryLogger(categoryName);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    private sealed class SipsorceryLogger : ILogger
    {
        private readonly string _category;

        public SipsorceryLogger(string category)
        {
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            string message = $"{_category}: {formatter(state, exception)}";
            if (logLevel >= LogLevel.Error)
            {
                if (exception != null)
                {
                    AppLog.Error(exception, message);
                }
                else
                {
                    AppLog.Error(message);
                }
            }
            else
            {
                AppLog.Warn(message);
            }
        }
    }
}
