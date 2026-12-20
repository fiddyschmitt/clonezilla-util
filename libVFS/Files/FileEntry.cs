using libVFS.Folders;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace libVFS.Files
{
    public abstract class FileEntry : FileSystemEntry
    {
        public long Length { get; set; }

        //serialises access to the stream(s) backing this file. GetStream() can return one shared stream
        //for every open handle, so seek+read pairs from different handles must not interleave.
        public readonly object ReadLock = new();

        //when true, each GetStream() call returns a new stream which the caller owns (and must dispose).
        //when false, GetStream() returns a single shared stream which must not be disposed by callers.
        public virtual bool CreatesNewStreamPerCall => true;

        public abstract Stream GetStream();

        /// <summary>Opens the file for a client's handle: what a mount provider reads the handle's data through, and
        /// disposes when the client closes it.</summary>
        public FileHandle Open() => new(this);

        //one reusable stream for reads that come with no open handle to read through (a memory-mapped, or paging,
        //read under Dokan) - so we can't use a per-handle stream as we do for normal reads
        Stream? handlelessStream;
        readonly object handlelessStreamLock = new();

        /// <summary>
        /// Serves a read at an absolute offset that has no handle to go through: under Dokan a memory-mapped (paging)
        /// read arrives with no handle context. Rather than opening (and disposing) a stream per page fault we keep one
        /// reusable stream per file. Concurrent such reads of the same file are serialised; different files are
        /// independent.
        /// </summary>
        public int ReadWithoutHandle(byte[] buffer, long offset, int count)
        {
            if (CreatesNewStreamPerCall)
            {
                //a stream of our own (independent of any open handle); reuse it across page faults instead
                //of re-creating one each time. Such streams hold no scarce resource (e.g. the native
                //extractor's PooledNativeItemStream borrows a worker only per read), so keeping one is cheap.
                lock (handlelessStreamLock)
                {
                    handlelessStream ??= GetStream();
                    handlelessStream.Position = offset;
                    return ReadFully(handlelessStream, buffer, 0, count);
                }
            }

            //one shared stream backs this file (same object normal reads use), so serialise on ReadLock
            lock (ReadLock)
            {
                var stream = GetStream();
                stream.Position = offset;
                return ReadFully(stream, buffer, 0, count);
            }
        }

        //The streams backing a served .img legitimately return short mid-file: CachingStream stops at a
        //cached-span boundary, PartcloneStream at one content-map run, SubStream after one base read. A
        //single Read here would hand a paging read a truncated count, which the memory manager treats as
        //end-of-data and zero-fills - serving wrong bytes in a mapped view. Loop to a full read (or EOF).
        //Reads EXACTLY `count` bytes at most: the handle-based path (FileHandle.Read) shares this, since
        //ReadAtLeast could fill a provider's whole buffer and serve bytes past the file's end (gh review F12).
        internal static int ReadFully(Stream stream, byte[] buffer, int bufferOffset, int count)
        {
            var total = 0;
            while (total < count)
            {
                var read = stream.Read(buffer, bufferOffset + total, count - total);
                if (read <= 0) break;
                total += read;
            }
            return total;
        }

        public FileEntry(string name, Folder? parent) : base(name, parent)
        {
        }

        public override string ToString()
        {
            var result = $"{Name}";
            return result;
        }
    }
}
