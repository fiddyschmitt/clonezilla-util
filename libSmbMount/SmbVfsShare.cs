using LibSmb;
using libVFS;
using libVFS.Files;
using libVFS.Folders;
using libVFS.Serving;
using Serilog;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace libSmbMount
{
    /// <summary>
    /// Serves a virtual file system's tree (libVFS) as the file system of an SMB share: each call of the server is
    /// answered from the tree, and a client's open reads through a <see cref="FileHandle"/>, as under any other mount
    /// provider. Nothing here knows what the tree holds. The share is read-only, so every call that would change
    /// something is refused.
    /// <para>
    /// An alternate data stream opens by name ("file.txt:stream"), as the tree resolves the path; LibSmb answers no
    /// request for a file's list of streams, so over SMB streams are not listed (dir /r).
    /// </para>
    /// </summary>
    public sealed class SmbVfsShare(RootFolder root) : ISmbFileSystem
    {
        /// <summary>The tree finds a name whatever its case (Folder.GetChild), and the server's pattern matching follows.</summary>
        public bool CaseInsensitive => true;

        public ValueTask<SmbEntry?> StatAsync(string path, CancellationToken cancellationToken)
            => ValueTask.FromResult(Find(path) is { } entry ? ToSmbEntry(entry) : null);

#pragma warning disable CS1998   //an async iterator with nothing to await: the tree is in memory
        public async IAsyncEnumerable<SmbEntry> ListAsync(string path, [EnumeratorCancellation] CancellationToken cancellationToken)
#pragma warning restore CS1998
        {
            var entry = Find(path) ?? throw NotFound(path);
            if (entry is not Folder folder) throw new SmbFileSystemException(SmbFileSystemError.NotADirectory, $"'{path}' is not a folder.");

            //"." and ".." are not listed here: the server lists them itself, in every folder but the share's root, as
            //Dokan's library does for the tree.

            //Children is a snapshot, so the tree can still be growing
            foreach (var child in folder.Children)
            {
                if (child is UnlistedFolder) continue;   //reachable by its exact path, absent from listings
                yield return ToSmbEntry(child);
            }
        }

        public ValueTask<ISmbFile> OpenAsync(string path, SmbOpenMode mode, CancellationToken cancellationToken)
        {
            if (mode != SmbOpenMode.Read) throw ReadOnly();

            var entry = Find(path) ?? throw NotFound(path);
            if (entry is not FileEntry file) throw new SmbFileSystemException(SmbFileSystemError.IsADirectory, $"'{path}' is a folder.");

            try
            {
                return ValueTask.FromResult<ISmbFile>(new OpenVfsFile(file.Open(), ToVfsPath(path)));
            }
            catch (Exception ex)
            {
                //said in our log, as a failed open is under any provider; the client sees a failed open
                Log.Error(ex, $"Opening a stream for '{ToVfsPath(path)}' failed.");
                throw new SmbFileSystemException(SmbFileSystemError.Failed, $"'{path}' could not be opened: {ex.Message}", ex);
            }
        }

        public ValueTask CreateDirectoryAsync(string path, CancellationToken cancellationToken) => throw ReadOnly();

        public ValueTask DeleteAsync(string path, CancellationToken cancellationToken) => throw ReadOnly();

        public ValueTask RenameAsync(string fromPath, string toPath, bool replace, CancellationToken cancellationToken) => throw ReadOnly();

        public ValueTask SetTimesAsync(string path, DateTimeOffset? created, DateTimeOffset? modified, CancellationToken cancellationToken) => throw ReadOnly();

        /// <summary>The volume is ten times the size of the files it serves, the files taking their share of it: the
        /// same answer every mount provider gives.</summary>
        public ValueTask<SmbSpace?> GetSpaceAsync(CancellationToken cancellationToken)
        {
            var inUse = root.GetTotalFileBytes();
            var total = inUse * 10;
            return ValueTask.FromResult<SmbSpace?>(new SmbSpace(total, total - inUse));
        }

        //The server's paths are share-relative with forward slashes ("" is the root, "folder/file"); the tree's start
        //at the root with backslashes ("\folder\file"). A name's ':' passes through untouched, so "file.txt:stream"
        //reaches the tree, which resolves a stream as Windows does (RootFolder.GetEntryFromPath).
        static string ToVfsPath(string path) => "\\" + path.Replace('/', '\\');

        FileSystemEntry? Find(string path) => root.GetEntryFromPath(ToVfsPath(path));

        /// <summary>An entry as the share shows it: the tree's own facts (libVFS), in the server's structure. Its
        /// attributes come out as <see cref="FileSystemEntry.Attributes"/> has them: a folder DIRECTORY, a file NORMAL,
        /// or READONLY when it is read-only itself.</summary>
        internal static SmbEntry ToSmbEntry(FileSystemEntry entry) => new(
            entry.Name,
            entry is Folder,
            entry is FileEntry file ? file.Length : 0,
            ToTime(entry.Modified),
            ReadOnly: entry is FileEntry && entry.ReadOnly,
            Created: ToTime(entry.Created));

        //A time the tree does not have (a folder the image's listing never mentioned) is the earliest one, which the
        //server writes as "no time", as Dokan does. Asked as a local time it would not even convert.
        static readonly DateTime EarliestFileTime = new(1601, 1, 2, 0, 0, 0, DateTimeKind.Utc);

        static DateTimeOffset ToTime(DateTime time)
            => time < EarliestFileTime ? default : new DateTimeOffset(time.Kind == DateTimeKind.Utc ? time : time.ToUniversalTime());

        static SmbFileSystemException NotFound(string path) => new(SmbFileSystemError.NotFound, $"'{path}' does not exist.");

        static SmbFileSystemException ReadOnly() => new(SmbFileSystemError.ReadOnly, "This is a read-only virtual file system.");

        /// <summary>A client's open of a file. The server never overlaps one open's calls.</summary>
        sealed class OpenVfsFile(FileHandle handle, string vfsPath) : ISmbFile
        {
            public long Length => handle.Entry.Length;

            //The read runs to its end on the server's thread for this request, like a Dokan callback: the data is
            //decoded in this process, and there is nothing to wait for that is not this work.
            public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken cancellationToken)
            {
                //slow reads are reported, and the mount's stalls noticed, as under any provider. An SMB read has no
                //deadline to push out: the server tells the client it is still at it.
                using var watchdog = ReadWatchdog.Watch(new WatchedRead(vfsPath, offset, buffer.Length));

                try
                {
                    if (MemoryMarshal.TryGetArray<byte>(buffer, out var segment))
                    {
                        return ValueTask.FromResult(handle.Read(offset, segment.Array!, segment.Offset, segment.Count));
                    }

                    //not an array's memory (the server's replies are): through one
                    var rented = ArrayPool<byte>.Shared.Rent(buffer.Length);
                    try
                    {
                        var read = handle.Read(offset, rented, 0, buffer.Length);
                        rented.AsSpan(0, read).CopyTo(buffer.Span);
                        return ValueTask.FromResult(read);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(rented);
                    }
                }
                catch (Exception ex)
                {
                    //said in our log, as a failed read is under any provider; the client sees a failed read
                    Log.Error(ex, $"Reading '{vfsPath}' at offset {offset} failed.");
                    throw new SmbFileSystemException(SmbFileSystemError.Failed, $"'{vfsPath}' could not be read: {ex.Message}", ex);
                }
            }

            public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken) => throw ReadOnly();

            public ValueTask SetLengthAsync(long length, CancellationToken cancellationToken) => throw ReadOnly();

            //a read-only volume has nothing to flush
            public ValueTask FlushAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

            public ValueTask DisposeAsync()
            {
                handle.Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
