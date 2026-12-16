using libCommon;
using libVFS.Files;
using libVFS.Folders;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace libVFS
{
    /// <summary>
    /// A file, a folder or an alternate data stream of the virtual file system: what it is called, where it is and what
    /// it is, with nothing about how a mount serves it. A mount provider (Dokan, SMB) turns these into its own
    /// structures, so the same tree is served by any of them.
    /// </summary>
    public abstract class FileSystemEntry
    {
        public string Name { get; set; }

        Folder? parent;
        public Folder? Parent
        {
            get
            {
                return parent;
            }
            set
            {
                parent = value;
                parent?.AddChild(this);
            }
        }
        public bool Hidden { get; set; } = false;
        public bool System { get; set; } = false;
        public bool ReadOnly { get; set; } = false;

        public FileSystemEntry(string name, Folder? parent)
        {
            Name = name;
            Parent = parent;
        }

        //--- NTFS alternate data streams ---------------------------------------------------------------------------
        //Served the way Windows serves them: a stream is not a child of any folder (folder listings never show it), it is
        //listed with its file's streams (dir /r, Get-Item -Stream *) and opened as "name:stream" (RootFolder.GetEntryFromPath).

        //This file's or folder's streams. Copy-on-write, so a listing can read it while a stream is being added; null
        //(no allocation) for the great majority of entries, which have none.
        FileEntry[]? alternateStreams;

        public IReadOnlyList<FileEntry> AlternateStreams => Volatile.Read(ref alternateStreams) ?? [];

        /// <summary>The file or folder this entry is an alternate data stream of (its Name is then the stream's name);
        /// null for ordinary files and folders.</summary>
        public FileSystemEntry? StreamHost { get; private set; }

        /// <summary>A stream that a listing of its file's streams leaves out, though it still opens by name, as Windows
        /// serves the Cloud Files platform's own streams inside a sync root.</summary>
        public bool Unlisted { get; init; }

        //serialises writers of alternateStreams (adding a stream is rare: once per stream, while the tree is built)
        static readonly object AlternateStreamsWriteLock = new();

        public void AddAlternateStream(FileEntry stream)
        {
            if (stream.Parent != null) throw new ArgumentException($"The stream '{stream.Name}' is already in a folder.", nameof(stream));
            stream.StreamHost = this;
            lock (AlternateStreamsWriteLock)
            {
                Volatile.Write(ref alternateStreams, [.. AlternateStreams, stream]);
            }
        }

        //Stream names are case-insensitive on NTFS. Few entries have more than one or two, so a scan is fine.
        public FileEntry? GetAlternateStream(string streamName)
        {
            foreach (var stream in AlternateStreams)
            {
                if (stream.Name.Equals(streamName, StringComparison.OrdinalIgnoreCase)) return stream;
            }
            return null;
        }

        /// <summary>
        /// This entry's streams as NTFS lists them (FindFirstStreamW: dir /r, Get-Item -Stream *): a file's own data as
        /// "::$DATA", then each alternate data stream as ":name:$DATA". A folder has no data of its own, so it lists only
        /// its alternate streams, if any. Asked of a stream, it lists the streams of that stream's file. An
        /// <see cref="Unlisted"/> stream is left out, as Windows leaves it out.
        /// </summary>
        public List<(string Name, long Length)> ListStreams()
        {
            var host = StreamHost ?? this;
            var streams = new List<(string Name, long Length)>();

            if (host is FileEntry file) streams.Add(("::$DATA", file.Length));
            foreach (var stream in host.AlternateStreams)
            {
                if (stream.Unlisted) continue;
                streams.Add(($":{stream.Name}:$DATA", stream.Length));
            }
            return streams;
        }

        public DateTime Modified;
        public DateTime Created;
        public DateTime Accessed;

        /// <summary>
        /// The attributes the entry is served with: DIRECTORY for a folder, and whichever of hidden, system and read-only
        /// were set on it. A file with none of them is FILE_ATTRIBUTE_NORMAL, as NTFS and FAT report it. NTFS reports a
        /// stream, a folder's too, with its host's attributes less DIRECTORY, so a stream is NORMAL here as well. With
        /// attributes of 0, Python 3.12+ counted no file on the mount as a file: os.path.isfile and pathlib's is_file()
        /// need them non-zero.
        /// </summary>
        public FileAttributes Attributes
        {
            get
            {
                var attributes = this is Folder ? FileAttributes.Directory : 0;

                if (Hidden) attributes |= FileAttributes.Hidden;
                if (System) attributes |= FileAttributes.System;
                if (ReadOnly) attributes |= FileAttributes.ReadOnly;

                return attributes == 0 ? FileAttributes.Normal : attributes;
            }
        }

        public List<FileSystemEntry> Ancestors
        {
            get
            {
                //walk the parent chain (this -> ... -> root), then reverse to root-first.
                //Equivalent to Recurse(a => a.Parent).Reverse().ToList() but without the
                //iterator/closure overhead; Ancestors is read on the mount's serving paths.
                var ancestors = new List<FileSystemEntry>();
                for (FileSystemEntry? node = this; node != null; node = node.Parent)
                {
                    ancestors.Add(node);
                }
                ancestors.Reverse();

                return ancestors;
            }
        }

        public string FullPath
        {
            get
            {
                //compute Ancestors once (it allocates a list) instead of walking the chain twice
                var ancestors = Ancestors;

                var folderPath = ancestors
                                .Where(a => a is not RootFolder)
                                .Select(a => a.Name)
                                .ToString("\\");

                var root = ancestors
                            .OfType<RootFolder>()
                            .FirstOrDefault()?.MountPoint ?? "";

                var fullPath = Path.Combine(root, folderPath);

                return fullPath;
            }
        }

        public override string ToString()
        {
            var result = Name;
            return result;
        }
    }
}
