namespace libVFS.Files
{
    /// <summary>
    /// One open of a <see cref="FileEntry"/>: what a mount provider keeps for a client's handle and reads its data
    /// through. Every provider reads a file the same way through it.
    /// <para>
    /// An entry that hands out a new stream per open (<see cref="FileEntry.CreatesNewStreamPerCall"/>) gives the handle
    /// a stream of its own: reads through different handles of one file then run side by side, and only reads through
    /// the same handle take turns. An entry with one shared stream (a partition served as an image file) is read through
    /// that stream by every handle, one read at a time, and the stream outlives the handle.
    /// </para>
    /// </summary>
    public sealed class FileHandle : IDisposable
    {
        readonly Stream stream;
        readonly bool ownsStream;

        //serialises the seek+read pairs through this handle's stream: the handle's own lock when the stream is its own,
        //the entry's when every handle shares one stream
        readonly object readLock;

        internal FileHandle(FileEntry entry)
        {
            Entry = entry;
            stream = entry.GetStream();
            ownsStream = entry.CreatesNewStreamPerCall;
            readLock = ownsStream ? new object() : entry.ReadLock;
        }

        /// <summary>The file this is an open of.</summary>
        public FileEntry Entry { get; }

        /// <summary>
        /// Reads the file's bytes from <paramref name="offset"/> into <paramref name="buffer"/> at
        /// <paramref name="bufferOffset"/>: <paramref name="count"/> of them, or as many as the file has left. It never
        /// returns short mid-file (a short read looks like the end of the file to many clients) and never serves bytes
        /// past the file's end, even if the stream behind it is longer than the entry.
        /// </summary>
        public int Read(long offset, byte[] buffer, int bufferOffset, int count)
        {
            var toRead = (int)Math.Clamp(Entry.Length - offset, 0, count);   //negative past the end
            lock (readLock)
            {
                stream.Position = offset;
                return FileEntry.ReadFully(stream, buffer, bufferOffset, toRead);
            }
        }

        /// <summary>Closes the handle. Only a stream the handle owns is disposed; a shared stream (a mounted partition
        /// image) lives as long as the virtual file system.</summary>
        public void Dispose()
        {
            if (!ownsStream) return;

            //the lock is pure defence: a provider closes a handle only once no read through it can still be running
            lock (readLock)
            {
                try
                {
                    stream.Dispose();
                }
                catch { }
            }
        }
    }
}
