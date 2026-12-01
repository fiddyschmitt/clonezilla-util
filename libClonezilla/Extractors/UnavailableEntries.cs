using lib7Zip;
using libCommon.Logging;
using Serilog;
using System;
using System.Collections.Generic;
using System.Linq;

namespace libClonezilla.Extractors
{
    /// <summary>
    /// Leaves out the entries whose content can't be served (<see cref="ArchiveEntry.Unavailable"/>), along with their
    /// alternate data streams. list, extract and mount all filter through this, so they agree. The cached file list keeps
    /// such entries, so every run, not just the one that listed the partition, logs how many were left out and why.
    ///
    /// It also reports the entries whose data isn't all in the image (<see cref="ArchiveEntry.MissingData"/>). Those are
    /// served, reading zeros where their data is missing, so every run says how many there are, and the log file lists
    /// them. And it marks the streams Windows serves only by name (<see cref="CloudFilesStreams"/>).
    /// </summary>
    public static class UnavailableEntries
    {
        public static List<ArchiveEntry> Exclude(List<ArchiveEntry> entries, string logPrefix)
        {
            var kept = ExcludeUnavailable(entries, logPrefix);
            ReportMissingData(kept, logPrefix);
            CloudFilesStreams.Mark(kept);
            return kept;
        }

        static List<ArchiveEntry> ExcludeUnavailable(List<ArchiveEntry> entries, string logPrefix)
        {
            HashSet<string>? unavailablePaths = null;
            var counts = new SortedDictionary<ContentUnavailable, int>();
            foreach (var entry in entries)
            {
                if (entry.Unavailable == ContentUnavailable.None) continue;
                (unavailablePaths ??= new HashSet<string>(StringComparer.Ordinal)).Add(entry.Path);
                counts[entry.Unavailable] = counts.GetValueOrDefault(entry.Unavailable) + 1;
            }
            if (unavailablePaths == null) return entries;

            var kept = entries
                        .Where(entry => entry.Unavailable == ContentUnavailable.None
                                     && !(entry.IsAltStream && unavailablePaths.Contains(ArchiveEntry.SplitAltStreamPath(entry.Path).HostPath)))
                        .ToList();

            var reasons = string.Join(", ", counts.Select(kv => $"{kv.Value:N0} {Describe(kv.Key)}"));
            var message = $"{logPrefix} Left out {unavailablePaths.Count:N0} file(s) whose content isn't in this image or can't be read from it: {reasons}.";
            if (counts.ContainsKey(ContentUnavailable.WofUnsupported))
                Log.Warning(message);
            else
                Log.Information(message);

            return kept;
        }

        static string Describe(ContentUnavailable reason) => reason switch
        {
            ContentUnavailable.WofExternal => "backed by an external .wim file (WIMBoot)",
            ContentUnavailable.WofUnsupported => "WOF-compressed in a form that can't be decoded",
            ContentUnavailable.OnlineOnly => "online-only cloud files, whose content wasn't downloaded (such as OneDrive's Files On-Demand)",
            _ => reason.ToString(),
        };

        /// <summary>
        /// Logs how many entries have data that isn't in the image, and lists them in the log file only, since there can
        /// be many. Returns how many there are.
        /// </summary>
        internal static int ReportMissingData(List<ArchiveEntry> entries, string logPrefix)
        {
            var missing = entries.Where(entry => entry.MissingData).ToList();
            if (missing.Count == 0) return 0;

            var streams = missing.Count(entry => entry.IsAltStream);
            var what = streams == 0 ? $"{missing.Count:N0} file(s)" : $"{missing.Count - streams:N0} file(s) and {streams:N0} alternate data stream(s)";
            Log.Warning($"{logPrefix} {what} have data that isn't in this image, so those parts read as zeros. The volume wasn't cleanly shut down " +
                        $"before it was imaged, and the image lacks some of its last writes. The log file lists them.");

            var fileOnly = LogFileOnly.Logger;
            foreach (var entry in missing) fileOnly.Information($"{logPrefix} Data missing from the image: {entry.Path}");
            return missing.Count;
        }
    }
}
