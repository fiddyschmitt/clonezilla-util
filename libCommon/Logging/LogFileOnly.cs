using Serilog;

namespace libCommon.Logging
{
    /// <summary>
    /// Lines for the log file only, never the console: a long list that a summary line on the console refers to, such as
    /// the files whose data isn't all in an image. Events carry the <see cref="Property"/> property; the console sink
    /// excludes them.
    /// </summary>
    public static class LogFileOnly
    {
        public const string Property = "LogFileOnly";

        /// <summary>The logger to write such lines through. Taken per call, so it follows <see cref="Log.Logger"/>
        /// however late that is configured.</summary>
        public static ILogger Logger => Log.ForContext(Property, true);
    }
}
