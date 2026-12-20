using libCommon;
using libCommon.Streams;
using System;
using System.IO;
using XzSeekable;

namespace libClonezilla.Decompressors
{
    /// <summary>Emits the xz checkpoint-index build progress in the house log format, every ~1 GB of
    /// output. Implements IProgress directly (not Progress&lt;T&gt;) so reports stay synchronous.</summary>
    public class XzBuildProgressLogger : IProgress<XzIndexProgress>
    {
        const long IntervalBytes = 1L * 1024 * 1024 * 1024;
        long nextAt = IntervalBytes;

        public void Report(XzIndexProgress value)
        {
            if (value.UncompressedBytesProduced < nextAt) return;
            var percentThroughCompressedSource = value.CompressedTotalBytes > 0
                ? 100.0 * value.CompressedBytesProcessed / value.CompressedTotalBytes
                : 0;
            Serilog.Log.Information($"Indexed {value.UncompressedBytesProduced.BytesToString()}. ({percentThroughCompressedSource:N1}% through source file)");
            nextAt = (value.UncompressedBytesProduced / IntervalBytes + 1) * IntervalBytes;
        }
    }

    /// <summary>
    /// Bridges an XzSeekable serve stream (either <c>XzBlockIndexedStream</c> for multi-block xz via
    /// the native block index, or <c>XzIndexedStream</c> for single-block xz via a checkpoint index)
    /// into this codebase: implements <see cref="IReadSuggestor"/> as 32 MB-aligned sub-spans within
    /// the containing block/point span, so the CachingStream layer reads pooled-buffer-sized segments.
    /// The <paramref name="spanOf"/> delegate returns that containing span for a position, and
    /// <paramref name="createView"/> mints an independent cursor over the same source/index (both
    /// XzSeekable stream types expose <c>CreateView()</c>; views are documented concurrent-safe -
    /// own position, shared compressed source behind a gate, per-resume decoder, thread-safe lazy
    /// window loads). Mirrors <see cref="SeekableZstdStream"/>.
    /// </summary>
    public class SeekableXzStream(Stream inner, Func<long, (long Start, long End)> spanOf, Func<Stream> createView, IDisposable? owned = null) : Stream, IReadSuggestor, IPositionalReader
    {
        const long RecommendationSubSpanBytes = 32L * 1024 * 1024;

        //Absolute positional read (IPositionalReader): each call takes its own independent view, so
        //concurrent ReadAt calls decode in parallel - this is what routes xz onto CachingStream's
        //concurrent single-flight path (Batch 10). Loops because views return short at point-span
        //and fill-span boundaries.
        public int ReadAt(long readPosition, byte[] buffer, int offset, int count)
        {
            using var view = createView();
            view.Position = readPosition;
            var total = 0;
            while (total < count)
            {
                var n = view.Read(buffer, offset + total, count - total);
                if (n == 0) break;
                total += n;
            }
            return total;
        }

        public (long Start, long End) GetRecommendation(long start)
        {
            if (start >= inner.Length) return (start, start);

            var (spanStart, spanEnd) = spanOf(start);
            var subSpanIndex = (start - spanStart) / RecommendationSubSpanBytes;
            var subSpanStart = spanStart + subSpanIndex * RecommendationSubSpanBytes;
            var subSpanEnd = Math.Min(subSpanStart + RecommendationSubSpanBytes, spanEnd);
            return (subSpanStart, subSpanEnd);
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            //CachingStream issues ONE Read per recommendation and requires it to cover the requested
            //range; the inner stream short-reads at block/point boundaries, so loop.
            var total = 0;
            while (total < count)
            {
                var n = inner.Read(buffer, offset + total, count - total);
                if (n == 0) break;
                total += n;
            }
            return total;
        }

        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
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
                inner.Dispose();
                owned?.Dispose();   //the read-ahead layer between the decoder and the compressed file
            }
            base.Dispose(disposing);
        }
    }
}
