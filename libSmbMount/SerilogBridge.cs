using Microsoft.Extensions.Logging;
using Serilog.Events;

namespace libSmbMount
{
    /// <summary>The SMB server's log (connections at debug, requests at trace, failures as warnings) in ours.</summary>
    sealed class SerilogBridge : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && Serilog.Log.IsEnabled(ToSerilog(logLevel));

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            Serilog.Log.Write(ToSerilog(logLevel), exception, "{SmbServerMessage:l}", formatter(state, exception));
        }

        static LogEventLevel ToSerilog(LogLevel level) => level switch
        {
            LogLevel.Trace => LogEventLevel.Verbose,
            LogLevel.Debug => LogEventLevel.Debug,
            LogLevel.Information => LogEventLevel.Information,
            LogLevel.Warning => LogEventLevel.Warning,
            LogLevel.Error => LogEventLevel.Error,
            _ => LogEventLevel.Fatal,
        };
    }
}
