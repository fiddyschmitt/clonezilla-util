using libCommon.Logging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace libCommon.Streams
{
    /// <summary>
    /// Reads a compressed file a whole span at a time for decoders that ask for it in small pieces.
    ///
    /// The seekable decoders (zstd, xz, gzip) resume at a point of their index and pull compressed input through
    /// one shared, locked source in pieces of 128 KiB to 1 MiB. With several readers decoding different spans, their
    /// pieces reach the disk one at a time and in turn, so on a hard disk nearly every piece pays a seek. Measured
    /// 2026-12-18 on the golden zst leg with the compressed image out of Windows' memory: 35 MB/s at 13 ms a read,
    /// the exe on half a core, 2.0 spans a second, the leg 3 h 11 min against 29 min with the image in memory. The
    /// same 13 MiB spans read off that disk by a scratch program, 16 in progress and taken in turn: 1.9 spans/s in
    /// 512 KiB pieces, 3.2 in 1 MiB, 5.6 in 4 MiB, 7.5 in 8 MiB, 9.3 read whole.
    ///
    /// So this stream is told where the spans start (the index points' compressed offsets). A read that it cannot
    /// serve from memory fetches from there to the start of the next span in one request, and one more piece beyond
    /// it, for a decoder that fills its input buffer past the end of its span (gzip's does); the pieces that follow
    /// are copied out of that. A span longer than <see cref="MaxReadAhead"/> is fetched that much at a time.
    ///
    /// The fetched bytes are held in a pooled array only until the reader gets to the span's end, or for
    /// <see cref="IdleMs"/> if it stops short (a read of part of a span), or until <see cref="MaxWindows"/> newer
    /// ones are held. That is 16 MiB a decode in progress at the most.
    ///
    /// With it, the same zst leg the same evening: 1 h 54 min. E: gave 91 MB/s where it had given 36, and each
    /// cache miss took 0.19 s of the leg where it had taken 0.48 (there were half as many again, 35.5k against
    /// 23.9k: other programs' commit left the cache 3 GB smaller that evening). That is what the disk has: a miss
    /// reads about 23 MiB of compressed input in both runs, not 13, because zstd's index points are 64 MiB of
    /// output apart and the cache asks for 32 MiB halves, so a miss on a second half decodes the first again. It
    /// is also why 16 MiB suits zstd: a first half needs about that much of its span, and a second half one more
    /// fetch.
    ///
    /// xz and gzip gain less: their pieces are larger against what a miss reads (xz 1 MiB of 7, gzip 128 KiB of
    /// 2 MiB). Each leg run both ways in one night (2026-12-19, the same exe with and without the span starts):
    /// xz 1 h 43 min against 1 h 57, a miss 181 ms of the leg against 214; gzip's misses 73 ms against 78.
    ///
    /// Until it is told where the spans start it reads nothing ahead: a container's headers can be parsed through
    /// it first (multi-block xz), which is a few small reads at each block's start.
    ///
    /// Like any stream it serves one caller at a time: the decoders set Position and Read under their own lock.
    /// Read fills the caller's buffer unless the source ends. The source is not disposed with it.
    /// </summary>
    public sealed class ReadAheadStream : Stream
    {
        public const int MaxReadAhead = 16 * 1024 * 1024;
        public const int MaxWindows = 24;
        public const long IdleMs = 5_000;
        const long ReportEveryMs = 30_000;

        readonly Stream source;
        readonly string name;
        readonly long length;
        long[] spanStarts = [];                      // ascending; empty: nothing is read ahead
        readonly object gate = new();
        readonly List<Window> windows = [];
        Timer? idleTimer;
        long position;
        bool disposed;

        long fetches, fetchedBytes, directReads, directBytes, servedBytes, lastReportTick;

        sealed class Window
        {
            public long Start, End;                  // the bytes held: [Start, End) of the source
            public long ReleaseAt;                   // a reader that gets this far has what the span holds
            public byte[] Data = [];
            public long LastUsed;
        }

        /// <summary>Test seam: the clock that idle windows are timed by.</summary>
        internal Func<long> Clock = () => Environment.TickCount64;

        /// <summary>Requests made of the source to fill a window, and the bytes they returned.</summary>
        public long Fetches => Interlocked.Read(ref fetches);
        public long FetchedBytes => Interlocked.Read(ref fetchedBytes);
        /// <summary>Requests passed straight to the source (nothing to read ahead), and their bytes.</summary>
        public long DirectReads => Interlocked.Read(ref directReads);
        public long DirectBytes => Interlocked.Read(ref directBytes);
        /// <summary>Windows held now, and the bytes of pooled arrays they hold.</summary>
        public int WindowCount { get { lock (gate) return windows.Count; } }

        /// <param name="source">The compressed file. Seekable, read-only, of fixed length.</param>
        /// <param name="name">For the telemetry line.</param>
        public ReadAheadStream(Stream source, string name = "")
        {
            ArgumentNullException.ThrowIfNull(source);
            this.source = source;
            this.name = name;
            length = source.Length;
            lastReportTick = Clock();
        }

        /// <param name="spanStarts">Where in <paramref name="source"/> the decoders' spans start.</param>
        public ReadAheadStream(Stream source, IEnumerable<long> spanStarts, string name = "") : this(source, name) => SetSpanStarts(spanStarts);

        /// <summary>Where in the source the decoders' spans start. From here on, reads fetch to the next of these.</summary>
        public void SetSpanStarts(IEnumerable<long> starts)
        {
            ArgumentNullException.ThrowIfNull(starts);
            long[] sorted = [.. starts.Distinct().Order()];
            lock (gate) spanStarts = sorted;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                int total = 0;
                while (total < count)
                {
                    long p = position;
                    int want = (int)Math.Min(count - total, length - p);
                    if (want <= 0) break;

                    var window = FindWindow(p);
                    if (window != null)
                    {
                        int n = (int)Math.Min(want, window.End - p);
                        Buffer.BlockCopy(window.Data, (int)(p - window.Start), buffer, offset + total, n);
                        position = p + n;
                        total += n;
                        servedBytes += n;
                        window.LastUsed = Clock();
                        if (position >= window.ReleaseAt) Release(window);
                        continue;
                    }

                    //To the end of the span this request is in, and one request's worth beyond it. The next span
                    //start at or after the END of the request: gzip resumes a byte before its point, and that
                    //point is not where its span ends.
                    long spanEnd = NextSpanStart(p + want);
                    long fetch = spanStarts.Length == 0 ? want : Math.Min(Math.Min(spanEnd - p + want, MaxReadAhead), length - p);
                    if (fetch <= want)
                    {
                        //nothing to read ahead (no spans known, the request is as big as a window, or the source ends here)
                        int n = ReadSource(p, buffer, offset + total, want);
                        if (n == 0) break;
                        directReads++;
                        directBytes += n;
                        position = p + n;
                        total += n;
                        continue;
                    }

                    window = AddWindow(p, (int)fetch);
                    int got = ReadSource(p, window.Data, 0, (int)fetch);
                    fetches++;
                    fetchedBytes += got;
                    if (got == 0) { Release(window); break; }
                    window.End = p + got;
                    window.ReleaseAt = Math.Min(spanEnd, window.End);
                    //served from the window on the next pass
                }
                Report();
                return total;
            }
        }

        Window? FindWindow(long p)
        {
            for (int i = windows.Count - 1; i >= 0; i--)   // newest first
            {
                var w = windows[i];
                if (p >= w.Start && p < w.End) return w;
            }
            return null;
        }

        /// <summary>The first span start at or after <paramref name="p"/>; the source's length if there is none.</summary>
        long NextSpanStart(long p)
        {
            int i = Array.BinarySearch(spanStarts, p);
            if (i < 0) i = ~i;
            return i < spanStarts.Length ? spanStarts[i] : length;
        }

        Window AddWindow(long start, int size)
        {
            if (windows.Count >= MaxWindows)
            {
                var oldest = windows[0];
                foreach (var w in windows) if (w.LastUsed < oldest.LastUsed) oldest = w;
                Release(oldest);
            }
            var window = new Window { Start = start, End = start, ReleaseAt = start, Data = Buffers.BufferPool.Rent(size), LastUsed = Clock() };
            windows.Add(window);
            idleTimer ??= new Timer(_ => ReleaseIdle(), null, IdleMs, IdleMs);
            return window;
        }

        void Release(Window window)
        {
            if (!windows.Remove(window)) return;
            Buffers.BufferPool.Return(window.Data);
            window.Data = [];
        }

        /// <summary>Gives back the arrays of windows no reader has touched for <see cref="IdleMs"/>: a reader that
        /// stopped short of its span's end never reaches the point where its window is released.</summary>
        internal void ReleaseIdle()
        {
            lock (gate)
            {
                if (disposed) return;
                long now = Clock();
                for (int i = windows.Count - 1; i >= 0; i--)
                {
                    if (now - windows[i].LastUsed >= IdleMs) Release(windows[i]);
                }
                if (windows.Count == 0)
                {
                    idleTimer?.Dispose();
                    idleTimer = null;
                }
            }
        }

        /// <summary>Fills <paramref name="count"/> bytes from the source at <paramref name="p"/>, or as many as it has
        /// (a file in parts returns short where one part ends).</summary>
        int ReadSource(long p, byte[] buffer, int offset, int count)
        {
            source.Position = p;
            int total = 0;
            while (total < count)
            {
                int n = source.Read(buffer, offset + total, count - total);
                if (n == 0) break;
                total += n;
            }
            return total;
        }

        void Report()
        {
            if (!TelemetryLog.Enabled) return;
            long now = Clock();
            if (now - lastReportTick < ReportEveryMs) return;
            long seconds = (now - lastReportTick) / 1000;
            lastReportTick = now;
            if (fetches + directReads > 0)
            {
                TelemetryLog.Logger.Information($"READAHEAD {name} {seconds}s: {fetches:N0} fetches ({fetchedBytes.BytesToString()}), {directReads:N0} direct reads ({directBytes.BytesToString()}), {servedBytes.BytesToString()} served from memory, {windows.Count} window(s) held");
            }
            fetches = fetchedBytes = directReads = directBytes = servedBytes = 0;
        }

        public override long Position
        {
            get { lock (gate) return position; }
            set
            {
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                lock (gate) position = value;
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            lock (gate)
            {
                long target = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => position + offset,
                    SeekOrigin.End => length + offset,
                    _ => throw new ArgumentOutOfRangeException(nameof(origin)),
                };
                if (target < 0) throw new IOException("An attempt was made to move the position before the beginning of the stream.");
                position = target;
                return position;
            }
        }

        public override long Length => length;
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (gate)
                {
                    if (!disposed)
                    {
                        disposed = true;
                        for (int i = windows.Count - 1; i >= 0; i--) Release(windows[i]);
                        idleTimer?.Dispose();
                        idleTimer = null;
                    }
                }
            }
            base.Dispose(disposing);
        }
    }
}
