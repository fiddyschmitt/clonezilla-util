using System;
using System.IO;
using System.Threading;
using libCommon.Memory;
using libCommon.Streams;
using libCommon.Streams.Seekable;

namespace clonezilla_util_tests.Memory
{
    // A read that runs out of memory is tried again once the governor has freed what it can (2026-11-29: with the
    // machine's commit exhausted, ZstdSharp could not allocate a decoder, and 2 reads failed). Every test checks the
    // served bytes against the source, and that the native reservations balance.
    [TestClass]
    public class OutOfMemoryRetryTests
    {
        const int Span = FakePositionalSource.SpanSize;   // 64 KB

        static MemoryGovernor Gov() =>
            new(new FakeSampler(100L << 30).Sample, reserveBytes: 1L << 20, cacheCapBytes: 64L * Span, autoTick: false) { OutOfMemoryFirstWaitMs = 0 };

        static void Verify(byte[] buf, long pos, int n)
        {
            for (int i = 0; i < n; i++) Assert.AreEqual(FakePositionalSource.ByteAt(pos + i), buf[i], $"wrong byte at {pos + i}");
        }

        [TestMethod]
        public void DecodeOutOfMemory_IsTriedAgain_AfterTheCachesAreShed()
        {
            var g = Gov();
            var srcA = new FakePositionalSource(1L << 20);
            var srcB = new FakePositionalSource(1L << 20);
            using var a = new CachingStream(srcA, srcA, "a", g);
            using var b = new CachingStream(srcB, srcB, "b", g);
            var buf = new byte[Span];
            for (int i = 0; i < 8; i++) a.ReadAt((long)i * Span, buf, 0, buf.Length);
            Assert.AreEqual(8, a.SlotCount);

            srcB.ThrowOutOfMemoryWhen = call => call <= 2;   // b's first two decodes run out of memory
            Assert.AreEqual(5000, b.ReadAt(Span + 100, buf, 0, 5000));
            Verify(buf, Span + 100, 5000);

            Assert.AreEqual(2, g.OutOfMemoryRetryCount);
            Assert.AreEqual(3, srcB.DecodesPerSpan[Span]);
            Assert.AreEqual(MemoryGovernor.FloorSlots, a.SlotCount, "the other cache should be shed to its last spans");
            Assert.AreEqual(a.CachedBytes + b.CachedBytes, g.LiveNativeBytes);
        }

        [TestMethod]
        public void DecodeOutOfMemory_FailsAfterTheRetries_AndLeavesNothingBehind()
        {
            var g = Gov();
            var src = new FakePositionalSource(1L << 20) { ThrowOutOfMemoryWhen = _ => true };
            using var s = new CachingStream(src, src, "s", g);
            var buf = new byte[100];

            bool threw = false;
            try { s.ReadAt(Span, buf, 0, buf.Length); } catch (OutOfMemoryException) { threw = true; }
            Assert.IsTrue(threw, "the read should fail once the retries are used up");
            Assert.AreEqual(MemoryGovernor.OutOfMemoryRetries + 1, src.DecodesPerSpan[Span]);
            Assert.AreEqual(MemoryGovernor.OutOfMemoryRetries, g.OutOfMemoryRetryCount);
            Assert.AreEqual(0, g.LiveNativeBytes, "every attempt's reservation should be given back");

            src.ThrowOutOfMemoryWhen = null;   // memory again: the span must not be left in flight
            Assert.AreEqual(buf.Length, s.ReadAt(Span, buf, 0, buf.Length));
            Verify(buf, Span, buf.Length);
        }

        //A reader holding a native worker never waits for another reader's decode of its span: it decodes its own copy
        //(DecodeServeAndDrop). That is where the 2026-11-29 failures were.
        [TestMethod]
        public void OwnCopyDecodeOutOfMemory_IsTriedAgain()
        {
            var g = Gov();
            var src = new FakePositionalSource(1L << 20) { DecodeDelayMs = 300, EnteredDecode = new ManualResetEventSlim(false) };
            using var s = new CachingStream(src, src, "s", g);
            src.ThrowOutOfMemoryWhen = call => call == 2;   // call 1 is the first reader's decode; 2 is the worker's own copy

            var first = new Thread(() => { var b = new byte[100]; s.ReadAt(Span, b, 0, b.Length); });
            first.Start();
            Assert.IsTrue(src.EnteredDecode.Wait(5000), "the first reader's decode should have started");

            Exception? failure = null;
            var worker = new Thread(() =>
            {
                CachingStream.SuppressCoalesceWait = true;
                try
                {
                    var b = new byte[100];
                    Assert.AreEqual(b.Length, s.ReadAt(Span + 10, b, 0, b.Length));
                    Verify(b, Span + 10, b.Length);
                }
                catch (Exception ex) { failure = ex; }
            });
            worker.Start();
            worker.Join();
            first.Join();

            Assert.IsNull(failure, failure?.ToString());
            Assert.AreEqual(1, g.OutOfMemoryRetryCount);
            Assert.AreEqual(s.CachedBytes, g.LiveNativeBytes);
        }

        [TestMethod]
        public void LegacyPath_DecodeOutOfMemory_IsTriedAgain()
        {
            var g = Gov();
            var src = new FakeSeekableSource(1L << 20) { ThrowOutOfMemoryTimes = 2 };
            using var s = new CachingStream(src, src, "legacy", g);
            var buf = new byte[5000];

            Assert.AreEqual(buf.Length, s.ReadAt(Span + 1000, buf, 0, buf.Length));
            Verify(buf, Span + 1000, buf.Length);
            Assert.AreEqual(2, g.OutOfMemoryRetryCount);
            Assert.AreEqual(s.CachedBytes, g.LiveNativeBytes);
        }

        //A decoder that failed partway has advanced by an unknown number of bytes. A restart stream that read on from
        //it would serve shifted bytes without an error, so after a failure it starts a new decoder.
        [TestMethod]
        public void RestartStream_DecoderThatFailedPartway_IsReplaced()
        {
            var plan = new SequentialFailurePlan();
            int decoders = 0;
            using var s = new SeekableStreamUsingRestarts(() => { decoders++; return new FakeSequentialSource(1L << 20, plan); }, 1L << 20);
            var buf = new byte[10_000];

            //a read fails partway; the same position again (nothing to skip) must start a new decoder
            s.Seek(5000, SeekOrigin.Begin);
            plan.FailuresLeft = 1; plan.FailPast = 5777;
            Assert.ThrowsExactly<OutOfMemoryException>(() => s.Read(buf, 0, buf.Length));
            s.Seek(5000, SeekOrigin.Begin);
            int n = s.Read(buf, 0, buf.Length);
            Assert.AreEqual(buf.Length, n);
            Verify(buf, 5000, n);
            Assert.AreEqual(2, decoders, "the decoder that failed should be replaced");

            //a read straight after a failed one, with no seek between, resumes at the right byte too
            long at = s.Position;
            plan.FailuresLeft = 1; plan.FailPast = at + 123;
            Assert.ThrowsExactly<OutOfMemoryException>(() => s.Read(buf, 0, buf.Length));
            n = s.Read(buf, 0, buf.Length);
            Verify(buf, at, n);
            Assert.AreEqual(at + n, s.Position);

            //a seek that fails in its skip forward
            plan.FailuresLeft = 1; plan.FailPast = 100_000;
            Assert.ThrowsExactly<OutOfMemoryException>(() => s.Seek(200_000, SeekOrigin.Begin));
            s.Seek(200_000, SeekOrigin.Begin);
            n = s.Read(buf, 0, buf.Length);
            Verify(buf, 200_000, n);
        }

        //The two together: the legacy cache path tries a read again after a restart stream's decoder ran out of memory
        //partway, and must serve the right bytes, not ones shifted by however far the failed decoder got.
        [TestMethod]
        public void LegacyCacheOverRestartStream_OutOfMemoryPartway_ServesTheRightBytes()
        {
            var g = Gov();
            var plan = new SequentialFailurePlan();
            var restarts = new SeekableStreamUsingRestarts(() => new FakeSequentialSource(4L << 20, plan), 4L << 20);
            using var s = new CachingStream(restarts, null, "restarts", g);
            var buf = new byte[5000];

            Assert.AreEqual(buf.Length, s.ReadAt(10_000, buf, 0, buf.Length));
            Verify(buf, 10_000, buf.Length);

            long pos = 3L << 20;
            plan.FailuresLeft = 1; plan.FailPast = pos + 100;   // past the skip to pos, inside the read
            Assert.AreEqual(buf.Length, s.ReadAt(pos, buf, 0, buf.Length));
            Verify(buf, pos, buf.Length);
            Assert.AreEqual(1, g.OutOfMemoryRetryCount);
            Assert.AreEqual(s.CachedBytes, g.LiveNativeBytes);
        }
    }
}
