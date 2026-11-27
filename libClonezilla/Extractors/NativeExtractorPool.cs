using lib7Zip;
using lib7Zip.Native;
using Serilog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

namespace libClonezilla.Extractors
{
    /// <summary>
    /// A fixed pool of native 7-Zip workers (each its own open archive over its own view of the
    /// partition's decompressed stream). All workers are opened UP FRONT (constructor) so the slow
    /// filesystem-metadata parse (e.g. the NTFS $MFT over a compressed stream) happens at mount time,
    /// never inside a Dokan callback (whose ~20s timeout would otherwise surface as
    /// "Insufficient system resources").
    ///
    /// <see cref="Extract"/> returns a seekable, on-demand stream (no extraction, no temp file) that holds
    /// NO worker - it borrows one (<see cref="TakeWorker"/>/<see cref="ReturnWorker"/>) only for the
    /// duration of each Read. So opening a file is instant and never blocks (any number of files can be
    /// open at once); the pool size caps concurrent *reads*, not open handles. This avoids a slow/blocked
    /// Dokan CreateFile (which would surface as 0x800705AA once more than <c>instanceCount</c> files were
    /// open under the old per-handle-checkout model).
    /// </summary>
    public class NativeExtractorPool : IExtractor, IFileListProvider, IDisposable
    {
        readonly List<SevenZipExtractorUsingNative> workers;
        readonly BlockingCollection<SevenZipExtractorUsingNative> available;
        readonly List<ArchiveEntry> fileList;
        readonly Dictionary<string, (uint Index, long Size)> pathToItem;

        public NativeExtractorPool(Func<Stream> streamFactory, string sevenZipDllPath, int instanceCount)
        {
            workers = Enumerable
                        .Range(0, instanceCount)
                        .Select(_ => new SevenZipExtractorUsingNative(streamFactory, sevenZipDllPath))
                        .ToList();

            IReadOnlyList<NativeArchiveEntry> entries;
            try
            {
                // Open every worker up front, in PARALLEL. CachingStream serves each miss under its
                // cache lock, so concurrent opens proceed in natural lockstep: one worker decodes a
                // missed range while the rest block briefly, then hit it while still fresh. The old
                // sequential opens relied on the first worker's scan fitting in the cache budget -
                // on a large partition the scan cycles the LRU, and every later worker re-decodes
                // every range (measured on the 42 GB NTFS through bzip2: opens of 61+55+55+54 s;
                // in parallel the pool costs ~one scan). TEST_ANALYSIS.md #22 (Lead L9).
                var sw = Stopwatch.StartNew();
                try
                {
                    Parallel.ForEach(workers, worker => worker.EnsureOpen());
                }
                catch (AggregateException ae)
                {
                    //callers distinguish NotAnArchiveException, so surface the real failure
                    ExceptionDispatchInfo.Capture(ae.InnerExceptions[0]).Throw();
                }

                // The path->index mapping is identical across workers (same content, same enumeration order),
                // so build it once from the first worker and share it.
                entries = workers[0].GetEntries();
                Log.Information($"Opened {workers.Count} native 7z worker(s) in {sw.Elapsed.TotalSeconds:N1}s.");
            }
            catch
            {
                // Don't leak the partially-opened native archives if any worker failed to open
                // (e.g. NotAnArchiveException for a partition with no filesystem). The caller decides
                // whether that's fatal.
                workers.ForEach(w => w.Dispose());
                throw;
            }
            fileList = new List<ArchiveEntry>(entries.Count);
            pathToItem = new Dictionary<string, (uint, long)>(entries.Count, StringComparer.Ordinal);
            foreach (var e in entries)
            {
                //A WOF-compressed file's data lives compressed in its "WofCompressedData" stream. Windows hides that
                //stream (dir /r doesn't show it, and it can't be opened), so list, extract and mount leave it out too.
                if (e.IsAltStream && IsWofBackingStream(e.Path)) continue;

                //A WOF file whose content isn't in the image (WIMBoot) or can't be decoded, and an online-only cloud file,
                //would read back as zeros. Each stays in the list, marked, so that every run can report it
                //(UnavailableEntries), but it can't be opened.
                var unavailable = e.NotLocal ? ContentUnavailable.OnlineOnly : e.Wof switch
                {
                    WofState.External => ContentUnavailable.WofExternal,
                    WofState.Unsupported => ContentUnavailable.WofUnsupported,
                    _ => ContentUnavailable.None,
                };

                //The first entry for a path wins, as it does in the mount's tree (CreateTree keeps each path's first
                //entry). This kept the last, so a duplicated path could show one entry's size and serve another's
                //bytes; the list drops the duplicate too, so list, extract and mount agree (gh review F28).
                if (!pathToItem.TryAdd(e.Path, unavailable == ContentUnavailable.None ? (e.Index, e.Size) : UnavailableItem)) continue;
                fileList.Add(new ArchiveEntry(e.Path)
                {
                    IsFolder = e.IsDir,
                    IsAltStream = e.IsAltStream,
                    Wof = e.Wof == WofState.Decompressed ? e.WofAlgorithm : null,
                    Unavailable = unavailable,
                    INode = e.INode ?? -1,
                    Size = e.Size,
                    Modified = e.Modified ?? default,
                    Created = e.Created ?? default,
                    Accessed = e.Accessed ?? default,
                });
            }

            available = new BlockingCollection<SevenZipExtractorUsingNative>(new ConcurrentQueue<SevenZipExtractorUsingNative>());
            workers.ForEach(available.Add);
        }

        public IEnumerable<ArchiveEntry> GetFileList() => fileList;

        const string WofBackingStreamName = "WofCompressedData";

        //pathToItem's value for an entry whose content can't be served (ArchiveEntry.Unavailable)
        static readonly (uint Index, long Size) UnavailableItem = (uint.MaxValue, -1);

        static bool IsWofBackingStream(string streamPath) =>
            ArchiveEntry.SplitAltStreamPath(streamPath).StreamName.Equals(WofBackingStreamName, StringComparison.OrdinalIgnoreCase);

        public Stream Extract(string pathInArchive) => Extract(pathInArchive, missingData: false);

        public Stream Extract(string pathInArchive, bool missingData)
        {
            if (!pathToItem.TryGetValue(pathInArchive, out var item))
                throw new FileNotFoundException($"Entry not found in partition: {pathInArchive}");
            if (item == UnavailableItem)
                throw new IOException($"The content of '{pathInArchive}' isn't in this image, or can't be decoded from it (see ArchiveEntry.Unavailable).");

            //The returned stream holds no worker, so opening a file is instant and never blocks - any
            //number of files can be open concurrently. A worker is borrowed only per Read.
            return new PooledNativeItemStream(this, item.Index, item.Size, missingData);
        }

        //Borrow a worker for a single read. Blocks only while every worker is mid-read (brief), never
        //while files are merely open. Used by PooledNativeItemStream.
        internal SevenZipExtractorUsingNative TakeWorker()
        {
            try
            {
                return available.Take();
            }
            catch (InvalidOperationException) when (available.IsAddingCompleted)
            {
                throw new ObjectDisposedException(nameof(NativeExtractorPool));   //torn down while this reader waited
            }
        }

        internal void ReturnWorker(SevenZipExtractorUsingNative worker)
        {
            lock (disposeLock)
            {
                if (!disposed)
                {
                    available.Add(worker);
                    return;
                }
            }

            //The pool was torn down while this read held the worker. Dispose left it open for us - freeing it
            //then would have pulled the native archive out from under the read - so free it now.
            worker.Dispose();
        }

        readonly object disposeLock = new();
        bool disposed;

        //Frees only the idle workers: a worker borrowed by an in-flight read is freed by ReturnWorker when that
        //read finishes (gh review F29). CompleteAdding wakes any reader blocked in TakeWorker with
        //ObjectDisposedException. The BlockingCollection itself is left to the GC: disposing it would race
        //readers still inside Take.
        public void Dispose()
        {
            var idle = new List<SevenZipExtractorUsingNative>();
            lock (disposeLock)
            {
                if (disposed) return;
                disposed = true;
                available.CompleteAdding();
                while (available.TryTake(out var worker)) idle.Add(worker);
            }
            idle.ForEach(w => w.Dispose());
        }
    }
}
