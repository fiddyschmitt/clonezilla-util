using Serilog.Events;
using System;

namespace libCommon.Logging
{
    /// <summary>
    /// A line the user must not miss, written to the console wholly in a colour: green for good news, red for a problem.
    /// It is written like a log line (to stderr, with the time and level) and goes to the log file as one. The console
    /// log's own colours mark only a line's level, which is easy to read past.
    /// </summary>
    public static class ConsoleNotice
    {
        /// <summary>
        /// What serialises writes to the console: the console log is configured with it too (Program), so a coloured
        /// line and a log line never run into each other, and no log line takes this one's colour.
        /// </summary>
        public static readonly object ConsoleLock = new();

        /// <summary>Good news, in green.</summary>
        public static void Good(string message) => Write(message, ConsoleColor.Green, LogEventLevel.Information);

        /// <summary>A problem the user has to know about, in red.</summary>
        public static void Problem(string message) => Write(message, ConsoleColor.Red, LogEventLevel.Warning);

        /// <summary>The colour a notice of this level is written in.</summary>
        public static ConsoleColor ColourOf(LogEventLevel level) => level >= LogEventLevel.Warning ? ConsoleColor.Red : ConsoleColor.Green;

        static void Write(string message, ConsoleColor colour, LogEventLevel level)
        {
            //to the log file as a line like any other (never the console, which gets it in colour below)
            LogFileOnly.Logger.Write(level, "{Notice:l}", message);

            var line = $"[{DateTime.Now:HH:mm:ss} {(level >= LogEventLevel.Warning ? "WRN" : "INF")}] {message}";
            lock (ConsoleLock)
            {
                //a colour only where there is a console to show it: redirected, the line is plain text
                var coloured = false;
                try
                {
                    if (!Console.IsErrorRedirected)
                    {
                        Console.ForegroundColor = colour;
                        coloured = true;
                    }
                }
                catch { }

                try
                {
                    Console.Error.WriteLine(line);
                }
                finally
                {
                    if (coloured)
                    {
                        try { Console.ResetColor(); } catch { }
                    }
                }
            }
        }
    }
}
