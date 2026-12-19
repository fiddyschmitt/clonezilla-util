using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using libCommon.Streams;

namespace clonezilla_util_tests.Memory
{
    // ReadAheadStream stands between a seekable decoder and its compressed file. The decoders ask for their input
    // in pieces of 128 KB to 1 MB; on a hard disk, with several spans being decoded at once, each piece paid a seek
    // (2026-12-18: the golden zst leg at 2 spans a second with the compressed image out of memory, 9 a second when
    // the same spans were read whole). These tests pin what reaches the source, and that every byte served is the
    // source's.
    [TestClass]
    public class ReadAheadStreamTests
    {
        const int KB = 1024;
        const int MB = 1024 * 1024;

        /// <summary>A compressed file: deterministic bytes, and a record of every read made of it. Optionally in
        /// parts, as a Clonezilla image split into files is: a read stops where a part ends.</summary>
        sealed class RecordingSource(long length, long partSize = long.MaxValue) : Stream
        {
            public readonly List<(long Position, int Count)> Reads = [];
            public bool WasDisposed;
            long pos;

            public override int Read(byte[] buffer, int offset, int count)
            {
                lock (Reads) Reads.Add((pos, count));
                if (pos >= length) return 0;
                long partEnd = partSize == long.MaxValue ? length : Math.Min(length, (pos / partSize + 1) * partSize);
                int n = (int)Math.Min(count, partEnd - pos);
                for (int i = 0; i < n; i++) buffer[offset + i] = FakePositionalSource.ByteAt(pos + i);
                pos += n;
                return n;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                pos = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => pos + offset, _ => length + offset };
                return pos;
            }

            public override long Position { get => pos; set => pos = value; }
            public override long Length => length;
            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;
            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            protected override void Dispose(bool disposing) { WasDisposed = true; base.Dispose(disposing); }
        }

        /// <summary>One request of a decoder: Position, then Read, and every byte checked.</summary>
        static int ReadAndVerify(ReadAheadStream s, long position, int count, byte[]? scratch = null)
        {
            var buffer = scratch ?? new byte[count];
            s.Position = position;
            int n = s.Read(buffer, 0, count);
            for (int i = 0; i < n; i++)
            {
                if (buffer[i] != FakePositionalSource.ByteAt(position + i)) Assert.Fail($"wrong byte at {position + i}");
            }
            Assert.AreEqual(position + n, s.Position, "the position should have moved by what was read");
            return n;
        }

        /// <summary>A decoder working through [from, to) in pieces.</summary>
        static void ReadRange(ReadAheadStream s, long from, long to, int piece)
        {
            var scratch = new byte[piece];
            for (long p = from; p < to;)
            {
                int n = ReadAndVerify(s, p, (int)Math.Min(piece, to - p), scratch);
                Assert.IsTrue(n > 0, $"nothing read at {p}");
                p += n;
            }
        }

        [TestMethod]
        public void ASpanIsFetchedWholeOnItsFirstRead()
        {
            var source = new RecordingSource(20L * MB);
            using var s = new ReadAheadStream(source, [0, 3L * MB, 7L * MB, 12L * MB]);

            //zstd's decoder: 512 KB at a time, to exactly the end of its span
            ReadRange(s, 3L * MB, 7L * MB, 512 * KB);

            Assert.AreEqual(1, source.Reads.Count, "the span should have reached the source as one read");
            Assert.AreEqual((3L * MB, 4 * MB + 512 * KB), source.Reads[0], "from the first byte asked for to the next span's start, and one request beyond");
            Assert.AreEqual(1, s.Fetches);
            Assert.AreEqual(0, s.DirectReads);
            Assert.AreEqual(0, s.WindowCount, "a reader that has got to the end of its span has no more use for the window");
        }

        [TestMethod]
        public void SpansInProgressTogether_AreOneFetchEach()
        {
            const int span = 1 * MB, piece = 64 * KB, readers = 16;
            var source = new RecordingSource(64L * MB);
            using var s = new ReadAheadStream(source, Enumerable.Range(0, 64).Select(i => (long)i * span));

            //16 decoders, each on its own span (every third one of the file), their requests taken in turn
            var at = Enumerable.Range(0, readers).Select(r => (long)r * 3 * span).ToArray();
            var scratch = new byte[piece];
            for (int round = 0; round < span / piece; round++)
            {
                for (int r = 0; r < readers; r++) at[r] += ReadAndVerify(s, at[r], piece, scratch);
            }

            Assert.AreEqual(readers, source.Reads.Count, "sixteen spans, sixteen reads of the source: not one for each of the 256 requests");
            Assert.IsTrue(source.Reads.All(r => r.Count == span + piece), "each the span and one request beyond");
            Assert.AreEqual(0, s.WindowCount);
        }

        //gzip resumes a byte before its index point, asks for 128 KB whatever is left of the span, and so reads past
        //the span's end. The request that crosses the end must still come out of the one fetch.
        [TestMethod]
        public void ADecoderThatReadsPastItsSpan_IsServedFromTheSameFetch()
        {
            const int piece = 128 * KB;
            const long first = 1_000_000, second = 2_800_000;
            var source = new RecordingSource(8L * MB);
            using var s = new ReadAheadStream(source, [0, first, second, 5_000_000]);

            var scratch = new byte[piece];
            long p = first - 1;
            while (p < second) p += ReadAndVerify(s, p, piece, scratch);

            Assert.AreEqual(1, source.Reads.Count, "the request that crosses the span's end should not have gone to the source");
            Assert.AreEqual((first - 1, (int)(second - (first - 1)) + piece), source.Reads[0]);
            Assert.AreEqual(0, s.WindowCount, "and once the reader is past the span's end the window is given back");
        }

        [TestMethod]
        public void ASpanLongerThanTheLimit_IsFetchedThatMuchAtATime()
        {
            const int piece = 512 * KB;
            var source = new RecordingSource(60L * MB);
            using var s = new ReadAheadStream(source, [0, 40L * MB]);

            ReadRange(s, 0, 40L * MB, piece);

            CollectionAssert.AreEqual(
                new[] { (0L, 16 * MB), (16L * MB, 16 * MB), (32L * MB, 8 * MB + piece) },
                source.Reads,
                "16 MiB, 16 MiB, and the rest of the span with one request beyond");
            Assert.AreEqual(0, s.WindowCount);
        }

        [TestMethod]
        public void UntilItKnowsTheSpans_NothingIsReadAhead()
        {
            var source = new RecordingSource(8L * MB);
            using var s = new ReadAheadStream(source);

            //a container's headers being parsed: a few bytes here and there
            ReadAndVerify(s, 0, 12);
            ReadAndVerify(s, 4L * MB, 24);
            ReadAndVerify(s, 8L * MB - 12, 12);
            CollectionAssert.AreEqual(new[] { (0L, 12), (4L * MB, 24), (8L * MB - 12, 12) }, source.Reads, "each request should have gone to the source as it was");
            Assert.AreEqual(0, s.WindowCount);

            s.SetSpanStarts([12, 4L * MB]);
            source.Reads.Clear();
            ReadRange(s, 12, 4L * MB, 64 * KB);
            Assert.AreEqual(1, source.Reads.Count, "with the spans known, a span is one read");
        }

        //A read of part of a span (a file's bytes sit in its first megabytes) stops short of the span's end, so its
        //window is never used up. It is given back after a few idle seconds.
        [TestMethod]
        public void AReaderThatStopsShort_HasItsWindowGivenBackWhenIdle()
        {
            long clock = 1_000_000;
            var source = new RecordingSource(8L * MB);
            using var s = new ReadAheadStream(source, [0, 4L * MB]) { Clock = () => clock };

            ReadRange(s, 0, 1L * MB, 256 * KB);
            Assert.AreEqual(1, s.WindowCount, "the rest of the span is still held");

            clock += ReadAheadStream.IdleMs - 1;
            s.ReleaseIdle();
            Assert.AreEqual(1, s.WindowCount, "not before it has been idle long enough");

            clock += 1;
            s.ReleaseIdle();
            Assert.AreEqual(0, s.WindowCount, "after that it is given back");

            //and a reader that comes back for more of the span is served all the same
            source.Reads.Clear();
            ReadRange(s, 1L * MB, 4L * MB, 256 * KB);
            Assert.AreEqual(1, source.Reads.Count);
            Assert.AreEqual((1L * MB, 3 * MB + 256 * KB), source.Reads[0]);
        }

        [TestMethod]
        public void MoreSpansInProgressThanWindows_DropsTheOldest_AndStillServesTheRightBytes()
        {
            const int span = 256 * KB, piece = 16 * KB, readers = ReadAheadStream.MaxWindows + 4;
            var source = new RecordingSource(64L * MB);
            using var s = new ReadAheadStream(source, Enumerable.Range(0, 256).Select(i => (long)i * span));

            var at = Enumerable.Range(0, readers).Select(r => (long)r * 2 * span).ToArray();
            var scratch = new byte[piece];
            for (int round = 0; round < span / piece; round++)
            {
                for (int r = 0; r < readers; r++) at[r] += ReadAndVerify(s, at[r], piece, scratch);
                Assert.IsTrue(s.WindowCount <= ReadAheadStream.MaxWindows, "never more windows than the limit");
            }
            Assert.AreEqual(0, s.WindowCount, "every reader got to the end of its span");
        }

        [TestMethod]
        public void ASourceInParts_IsReadAcrossThePartBoundary()
        {
            //a span that straddles the end of one part file and the start of the next
            var source = new RecordingSource(8L * MB, partSize: 3L * MB);
            using var s = new ReadAheadStream(source, [0, 2L * MB, 5L * MB]);

            ReadRange(s, 2L * MB, 5L * MB, 512 * KB);

            Assert.AreEqual(1, s.Fetches, "one fetch");
            Assert.AreEqual(3L * MB + 512 * KB, s.FetchedBytes, "of the whole span, though the source returned it in two reads");
            Assert.AreEqual(2, source.Reads.Count);
        }

        [TestMethod]
        public void TheEndOfTheSource()
        {
            const long length = 5L * MB + 1234;
            var source = new RecordingSource(length);
            using var s = new ReadAheadStream(source, [0, 4L * MB]);

            //the last span runs to the end of the file; the last request comes back short, the next one empty
            var scratch = new byte[512 * KB];
            long p = 4L * MB;
            int n;
            while ((n = ReadAndVerify(s, p, scratch.Length, scratch)) > 0) p += n;

            Assert.AreEqual(length, p, "every byte up to the end, and no more");
            Assert.AreEqual(1, source.Reads.Count(r => r.Position < length), "in one read of the source");
            Assert.AreEqual(0, ReadAndVerify(s, length + 10, 100), "and nothing past the end");
            Assert.AreEqual(0, s.WindowCount);
        }

        [TestMethod]
        public void ARequestAsBigAsAWindow_GoesStraightToTheSource()
        {
            var source = new RecordingSource(40L * MB);
            using var s = new ReadAheadStream(source, [0, 30L * MB]);

            ReadAndVerify(s, 1L * MB, ReadAheadStream.MaxReadAhead);

            CollectionAssert.AreEqual(new[] { (1L * MB, ReadAheadStream.MaxReadAhead) }, source.Reads);
            Assert.AreEqual(1, s.DirectReads);
            Assert.AreEqual(0, s.WindowCount, "nothing was read ahead, so nothing is held");
        }

        //What the decoders do in a mount: many threads, each decoding its own span or part of one, every request
        //made under the decoders' shared lock. Whatever the interleaving and whichever windows get dropped, every
        //byte must be the source's.
        [TestMethod]
        public void ManyThreads_RandomSpansAndPieces_EveryByteIsTheSources()
        {
            const long length = 48L * MB;
            var seed = new Random(20261218);
            var starts = new SortedSet<long> { 0 };
            while (starts.Count < 200) starts.Add(seed.NextInt64(length));
            var startList = starts.ToArray();

            var source = new RecordingSource(length, partSize: 7L * MB + 333);
            using var s = new ReadAheadStream(source, startList);
            var decodersLock = new object();
            Exception? failure = null;

            var threads = new Thread[12];
            for (int t = 0; t < threads.Length; t++)
            {
                int id = t;
                threads[t] = new Thread(() =>
                {
                    try
                    {
                        var rng = new Random(1000 + id);
                        var scratch = new byte[300 * KB];
                        for (int run = 0; run < 150 && failure == null; run++)
                        {
                            //mostly from a span's start, sometimes from anywhere; a byte early now and then, as gzip does
                            long p = rng.Next(4) == 0 ? rng.NextInt64(length) : Math.Max(0, startList[rng.Next(startList.Length)] - rng.Next(2));
                            int piece = rng.Next(1, scratch.Length);
                            long stopAt = Math.Min(length, p + rng.NextInt64(1, 2L * MB));
                            while (p < stopAt)
                            {
                                int n;
                                lock (decodersLock) n = ReadAndVerify(s, p, piece, scratch);
                                if (n == 0) break;
                                p += n;
                            }
                        }
                    }
                    catch (Exception ex) { failure ??= ex; }
                });
                threads[t].Start();
            }
            foreach (var thread in threads) thread.Join();

            if (failure != null) throw new AssertFailedException($"a reader failed: {failure.Message}", failure);
            Assert.IsTrue(s.WindowCount <= ReadAheadStream.MaxWindows);
            Assert.IsTrue(s.Fetches > 0, "the test should have read ahead");
        }

        [TestMethod]
        public void Disposing_GivesTheWindowsBack_AndLeavesTheSourceOpen()
        {
            var source = new RecordingSource(8L * MB);
            var s = new ReadAheadStream(source, [0, 4L * MB]);
            ReadRange(s, 0, 1L * MB, 256 * KB);
            Assert.AreEqual(1, s.WindowCount);

            s.Dispose();

            Assert.AreEqual(0, s.WindowCount);
            Assert.IsFalse(source.WasDisposed, "the compressed file belongs to whoever opened it");
            Assert.ThrowsExactly<ObjectDisposedException>(() => s.Read(new byte[16], 0, 16));
            s.Dispose();   //twice is harmless
        }
    }
}
