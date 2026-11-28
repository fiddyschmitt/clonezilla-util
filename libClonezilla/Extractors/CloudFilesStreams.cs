using lib7Zip;
using System;
using System.Collections.Generic;
using System.Linq;

namespace libClonezilla.Extractors
{
    /// <summary>
    /// Windows' Cloud Files platform (OneDrive's Files On-Demand, and other sync apps built on it) keeps its own data in
    /// alternate data streams named "${3D0CE612-FDEE-43f7-8ACA-957BEC0CCBA0}.*": a sync root's identity on its folder
    /// (".SyncRootIdentity") and file metadata (".Metadata"). Inside a sync root, Windows' cloud filter leaves them out of
    /// every stream listing (dir /r, Get-Item -Stream *), so a copy leaves them behind, though a program can still open
    /// one by name. Outside a sync root they're ordinary streams. Checked on Windows 11 (build 28000).
    ///
    /// This marks them the same way (<see cref="ArchiveEntry.Unlisted"/>): list and extract leave them out, and the mount
    /// serves them by name without listing them.
    /// </summary>
    public static class CloudFilesStreams
    {
        public const string Prefix = "${3D0CE612-FDEE-43f7-8ACA-957BEC0CCBA0}";
        public const string SyncRootIdentity = Prefix + ".SyncRootIdentity";

        /// <summary>Marks the platform's streams on each sync root and everything under it. Returns how many.</summary>
        public static int Mark(List<ArchiveEntry> entries)
        {
            //the sync roots: the folders that carry the platform's identity stream
            List<string>? syncRoots = null;
            foreach (var entry in entries)
            {
                if (!entry.IsAltStream) continue;
                var (hostPath, streamName) = ArchiveEntry.SplitAltStreamPath(entry.Path);
                if (streamName.Equals(SyncRootIdentity, StringComparison.OrdinalIgnoreCase)) (syncRoots ??= []).Add(hostPath);
            }
            if (syncRoots == null) return 0;

            var marked = 0;
            foreach (var entry in entries)
            {
                if (!entry.IsAltStream) continue;
                var (hostPath, streamName) = ArchiveEntry.SplitAltStreamPath(entry.Path);
                if (!streamName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) continue;
                if (!syncRoots.Any(syncRoot => IsSameOrUnder(hostPath, syncRoot))) continue;
                entry.Unlisted = true;
                marked++;
            }
            return marked;
        }

        //NTFS names are case-insensitive. A sync root at the volume's root ("") holds everything.
        static bool IsSameOrUnder(string path, string folder) =>
            folder.Length == 0
            || path.Equals(folder, StringComparison.OrdinalIgnoreCase)
            || (path.Length > folder.Length && path[folder.Length] == '\\' && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
    }
}
