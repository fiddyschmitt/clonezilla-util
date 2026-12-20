using libCommon;
using libVFS.Files;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace libVFS.Folders
{
    public class RootFolder : Folder
    {
        public RootFolder(string mountPoint) : base("", null)
        {
            MountPoint = mountPoint;
        }

        /// <summary>Where the tree is served: a drive letter ("L:\"), a folder, or a share's UNC path. Set again once
        /// mounted, when the mount landed somewhere other than where it was asked for.</summary>
        public string MountPoint { get; set; }

        long? totalFileBytes;
        long totalFileBytesTick;
        readonly object totalFileBytesLock = new();

        /// <summary>
        /// The total length of the files served, from which a mount provider answers how big the volume is. Walking the
        /// whole tree is expensive and a volume is asked for its size often, so the sum is kept for ten seconds.
        /// </summary>
        public long GetTotalFileBytes()
        {
            lock (totalFileBytesLock)
            {
                var now = Environment.TickCount64;
                if (totalFileBytes == null || now - totalFileBytesTick > 10_000)
                {
                    long sum = 0;
                    _ = new Folder[] { this }
                        .Recurse(folder =>
                        {
                            var children = folder.Children.ToList();
                            sum += children.OfType<FileEntry>().Sum(file => file.Length);
                            return children.OfType<Folder>().ToList();
                        })
                        .ToList();

                    totalFileBytes = sum;
                    totalFileBytesTick = now;
                }

                return totalFileBytes.Value;
            }
        }

        //The entry at `path` (the "\folder\file" form a mount provider turns its clients' paths into), or null. The last component may be a folder or a file; every
        //earlier one must be a folder. (A requesting-PID parameter, read only by commented-out restriction code, and a
        //create-missing-folders mode, used only by a commented-out method, were removed as dead code.)
        //
        //An alternate data stream is addressed as Windows addresses one: "\folder\file:stream" or "\folder\file:stream:$DATA",
        //and "\folder\file::$DATA" is the file's own data. A literal name is matched first, because a Linux file system
        //can name a file with colons (Perl's man pages are named like "File::Spec.3pm.gz").
        public FileSystemEntry? GetEntryFromPath(string path)
        {
            var entry = GetEntryFromLiteralPath(path);
            if (entry != null || !path.Contains(':')) return entry;

            if (!TrySplitStreamPath(path, out var hostPath, out var streamName)) return null;
            var host = GetEntryFromLiteralPath(hostPath);
            if (host == null) return null;
            if (streamName == null) return host as FileEntry;   //"::$DATA": a folder has no data of its own
            return host.GetAlternateStream(streamName);
        }

        /// <summary>
        /// Splits a path that names an alternate data stream - "\folder\file:stream", "\folder\file:stream:$DATA", or
        /// "\folder\file::$DATA" for the file's own data - into the host's path and the stream's name (null for the file's
        /// own data). False when the last component has no stream syntax, names an empty stream ("file:"), or names a
        /// stream type other than $DATA: only data streams are served.
        /// </summary>
        public static bool TrySplitStreamPath(string path, out string hostPath, out string? streamName)
        {
            hostPath = path;
            streamName = null;

            var leafStart = path.LastIndexOf('\\') + 1;
            var colon = path.IndexOf(':', leafStart);
            if (colon < 0) return false;
            if (colon == leafStart && leafStart > 1) return false;   //"\folder\:stream" names no file (only the root, "\:stream", is unnamed)

            var spec = path.AsSpan(colon + 1);
            var typeColon = spec.IndexOf(':');
            if (typeColon >= 0)
            {
                if (!spec[(typeColon + 1)..].Equals("$DATA", StringComparison.OrdinalIgnoreCase)) return false;
                spec = spec[..typeColon];
            }
            else if (spec.IsEmpty)
            {
                return false;
            }

            hostPath = path[..colon];
            streamName = spec.IsEmpty ? null : spec.ToString();
            return true;
        }

        FileSystemEntry? GetEntryFromLiteralPath(string path)
        {
            var pathComponents = path.Split(@"\", StringSplitOptions.RemoveEmptyEntries);

            if (pathComponents.Length == 0)
            {
                return this;
            }

            Folder currentFolder = this;
            for (int i = 0; i < pathComponents.Length; i++)
            {
                //O(1) lookup; GetChild returns the first child with this name (case-insensitive), folder or file
                var match = currentFolder.GetChild(pathComponents[i]);

                if (i == pathComponents.Length - 1) return match;
                if (match is not Folder subFolder) return null;   //missing, or a file used as a folder

                currentFolder = subFolder;
            }

            return null;
        }
    }
}
