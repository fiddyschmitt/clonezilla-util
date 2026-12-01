using System;
using System.IO;
using lib7Zip.Native;
using libCommon.Streams;
using Serilog;

namespace libClonezilla.Extractors
{
    /// <summary>
    /// A seekable, read-only stream over one archive item that borrows a <see cref="NativeExtractorPool"/>
    /// worker only for the duration of each <see cref="Read"/> - never for the lifetime of the open handle.
    ///
    /// This decouples "open file handles" from "native workers": an open handle holds no worker, so opening
    /// a file is instant and unbounded and can't block a Dokan CreateFile callback into a timeout (the
    /// 0x800705AA the old per-handle-checkout model risked once more than poolSize files were open on a
    /// partition). The pool size now caps concurrent *reads* instead. Each read re-opens the item on a
    /// pre-warmed worker and seeks to the current position; workers share the partition's decompression
    /// cache, so the re-seek is cheap.
    ///
    /// Not thread-safe: reads on a single instance must be serialised by the caller (the Dokan layer locks
    /// per handle). Different instances (different handles) are independent and run concurrently.
    ///
    /// For an entry whose data isn't all in the image (<see cref="lib7Zip.ArchiveEntry.MissingData"/>), a read 7-Zip
    /// can't decode is read again in blocks, and each block that can't be decoded reads as zeros (see
    /// <see cref="ReadZeroFillingUndecodable"/>).
    /// </summary>
    public sealed class PooledNativeItemStream : Stream
    {
        readonly NativeExtractorPool pool;
        readonly uint index;
        readonly long length;
        readonly bool missingData;
        long position;
        bool disposed;
        bool loggedZeroFill;

        internal PooledNativeItemStream(NativeExtractorPool pool, uint index, long length, bool missingData)
        {
            this.pool = pool;
            this.index = index;
            this.length = length;
            this.missingData = missingData;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get => position;
            set => position = value;   //logical only; applied when the next Read borrows a worker
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (count <= 0) return 0;

            var readFrom = position;

            var worker = pool.TakeWorker();   //held only for this read

            //We hold a scarce pool worker for this whole read, so the decompression cache below MUST NOT
            //block us on another reader's in-flight decode (that would pin the worker and starve the pool).
            //Tell it to decode independently instead of coalescing-and-waiting. (Restored on exit; the
            //mount-time worker-open path leaves this false and still gets lockstep coalescing.)
            var prevSuppress = CachingStream.SuppressCoalesceWait;
            CachingStream.SuppressCoalesceWait = true;
            int total;
            try
            {
                try
                {
                    total = ReadAt(worker, readFrom, buffer, offset, count);
                }
                catch (IOException ex) when (missingData && ex.HResult == NativeItemStream.DataError)
                {
                    var toEnd = (int)Math.Min(count, Math.Max(0L, length - readFrom));
                    total = ReadZeroFillingUndecodable((from, buf, off, n) => ReadAt(worker, from, buf, off, n),
                                                       readFrom, toEnd, buffer, offset, out var zeroed);
                    if (zeroed > 0 && !loggedZeroFill)
                    {
                        loggedZeroFill = true;
                        Log.Debug($"Item {index}: read {zeroed:N0} byte(s) at {readFrom:N0} as zeros, as its data there isn't in the image.");
                    }
                }
            }
            finally
            {
                CachingStream.SuppressCoalesceWait = prevSuppress;
                pool.ReturnWorker(worker);
            }

            position = readFrom + total;
            return total;
        }

        //Reads up to count bytes at from, through one item stream on the borrowed worker
        int ReadAt(SevenZipExtractorUsingNative worker, long from, byte[] buffer, int offset, int count)
        {
            using var item = worker.OpenItemStream(index, length);
            item.Seek(from, SeekOrigin.Begin);

            //Fill the buffer under this single worker borrow (the native item read can return short),
            //so one ReadFile maps to one worker borrow rather than one borrow per partial read.
            var total = 0;
            while (total < count)
            {
                var n = item.Read(buffer, offset + total, count - total);
                if (n == 0) break;
                total += n;
            }
            return total;
        }

        /// <summary>Reads up to count bytes at a position into buffer at offset, and returns how many it read.</summary>
        internal delegate int BlockReader(long from, byte[] buffer, int offset, int count);

        //The blocks a read 7-Zip can't decode is read again in. A failing block of the first size is read again in blocks
        //of the second, and one of those that still fails reads as zeros. An NTFS compression unit is 16 clusters, at
        //least 8 KiB, and a WOF chunk is 4 to 32 KiB; each is aligned to its size, so a 4 KiB block lies within one of
        //them, and zeroing it never zeroes data that does decode.
        internal const int ZeroFillOuterBlock = 64 * 1024;
        internal const int ZeroFillBlock = 4 * 1024;

        /// <summary>
        /// Reads count bytes at from, an entry with <see cref="lib7Zip.ArchiveEntry.MissingData"/>, after a read of them
        /// failed because 7-Zip couldn't decode them. An NTFS-compressed unit or a WOF chunk whose clusters aren't in the
        /// image reads as zeros, which don't decompress, so 7-Zip fails the whole read. This reads the range again in
        /// blocks, and each block that can't be decoded reads as zeros, as the entry's uncompressed parts already do where
        /// the image doesn't hold them. Any other failure, such as an error reading the image, still fails the read.
        /// Returns the bytes read: count, unless the entry ends sooner.
        /// </summary>
        internal static int ReadZeroFillingUndecodable(BlockReader read, long from, int count, byte[] buffer, int offset, out long zeroed)
        {
            zeroed = 0;
            return ReadBlocks(read, from, from + count, ZeroFillOuterBlock, buffer, offset - from, ref zeroed);
        }

        //Reads [from, end) in blocks of blockSize (aligned to it); bufferBase + position is where a position's byte goes
        static int ReadBlocks(BlockReader read, long from, long end, int blockSize, byte[] buffer, long bufferBase, ref long zeroed)
        {
            var position = from;
            while (position < end)
            {
                var blockEnd = Math.Min((position / blockSize + 1) * blockSize, end);
                var wanted = (int)(blockEnd - position);
                var at = (int)(bufferBase + position);
                int got;
                try
                {
                    got = read(position, buffer, at, wanted);
                }
                catch (IOException ex) when (ex.HResult == NativeItemStream.DataError)
                {
                    if (blockSize > ZeroFillBlock)
                    {
                        got = ReadBlocks(read, position, blockEnd, ZeroFillBlock, buffer, bufferBase, ref zeroed);
                    }
                    else
                    {
                        Array.Clear(buffer, at, wanted);
                        zeroed += wanted;
                        got = wanted;
                    }
                }

                position += got;
                if (got < wanted) break;   //the entry ended
            }
            return (int)(position - from);
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => position + offset,
                SeekOrigin.End => length + offset,
                _ => position
            };
            return position;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            disposed = true;   //holds no worker, so there is nothing to return to the pool
            base.Dispose(disposing);
        }
    }
}
