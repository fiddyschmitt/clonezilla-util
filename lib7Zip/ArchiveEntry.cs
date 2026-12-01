using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace lib7Zip
{
    public class ArchiveEntry
    {
        public string Path;

        //for System.Text.Json (fields are populated via IncludeFields)
        [System.Text.Json.Serialization.JsonConstructor]
        public ArchiveEntry()
        {
            Path = "";
        }

        public ArchiveEntry(string path)
        {
            Path = path;
        }

        public bool IsFolder;

        //An alternate data stream (NTFS "file:stream"). 7-Zip lists each as an item of its own, its Path the host file's or
        //folder's path + ':' + the stream's name (SplitAltStreamPath). Written to the cached file list only when true, so
        //the list doesn't grow by a field per entry.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool IsAltStream;

        //For a WOF-compressed NTFS file ("compact /exe", CompactOS), which lib7zNative decompresses on read: its compression.
        //Written only when set.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public Native.WofAlgorithm? Wof;

        //Why the entry's content can't be served, for an entry list, extract and mount leave out. It stays in the cached
        //file list so that every run can say how many were left out and why. Written only when set.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public ContentUnavailable Unavailable;

        //Part of the entry's data isn't in the image, so those parts read as zeros. Its NTFS volume wasn't cleanly shut
        //down before it was imaged, and partclone didn't store clusters the volume's bitmap didn't yet show in use (see
        //NtfsMissingData). Written only when set.
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
        public bool MissingData;

        //An alternate data stream Windows serves only by name: no listing shows it (dir /r, Get-Item -Stream *), so copies
        //leave it behind, but a program can still open it. The Cloud Files platform's own streams inside a sync root are
        //like that (see CloudFilesStreams). Worked out from the list on every run, so not cached.
        [System.Text.Json.Serialization.JsonIgnore]
        public bool Unlisted;

        //7-Zip's kpidINode: for NTFS, the file's MFT record number, which its alternate data streams share. -1 when the
        //handler reports none. Known only when the list comes from 7-Zip, not from the cached file list, which doesn't
        //hold it.
        [System.Text.Json.Serialization.JsonIgnore]
        public long INode = -1;

        public long Size;
        public DateTime Modified;
        public DateTime Created;
        public DateTime Accessed;
        public long? Offset;

        /// <summary>
        /// Splits an alternate data stream's path ("folder\file.txt:name") into its host's path and the stream's name. A
        /// stream name can't contain ':', so the host is everything before the last one. A stream of the root folder has
        /// the host path "".
        /// </summary>
        public static (string HostPath, string StreamName) SplitAltStreamPath(string path)
        {
            var colon = path.LastIndexOf(':');
            if (colon < 0) throw new ArgumentException($"Not an alternate data stream's path: '{path}'", nameof(path));
            return (path[..colon], path[(colon + 1)..]);
        }

        public override string ToString()
        {
            return Path;
        }
    }

    /// <summary>Why an entry's content can't be served. Serving it anyway would mean serving zeros.</summary>
    public enum ContentUnavailable : byte
    {
        None = 0,

        /// <summary>A WOF-compressed file backed by an external .wim file (WIMBoot): its content isn't in this file system.</summary>
        WofExternal = 1,

        /// <summary>A WOF-compressed file in a form lib7zNative can't decode.</summary>
        WofUnsupported = 2,

        /// <summary>
        /// An online-only file of a cloud sync app (OneDrive's Files On-Demand, or another built on Windows' Cloud Files
        /// API): its content was never downloaded, or only partly, so it isn't in this image. NTFS marks it
        /// FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS.
        /// </summary>
        OnlineOnly = 3,
    }
}
