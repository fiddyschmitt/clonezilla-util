using System;
using libCommon.Memory;

namespace clonezilla_util_tests.Memory
{
    // Fast in-process tests of the governor's accounting, eviction, shrink, cap, and never-block behaviour.
    // Every governor is driven by a FakeSampler with autoTick:false, so decisions are deterministic. Values
    // are GB-scale so the reserve's 256 MB floor / 90%-of-total ceiling never distort the arithmetic
    // (FakeCache slots are plain numbers, not real allocations, so any size is cheap).
    [TestClass]
    public class MemoryGovernorTests
    {
        const long GB = 1L << 30;

        static MemoryGovernor Gov(FakeSampler fs, long reserve, long cap = long.MaxValue) =>
            new MemoryGovernor(fs.Sample, reserve, cap, autoTick: false);

        [TestMethod]
        public void Admit_And_Release_Balance()
        {
            var g = Gov(new FakeSampler(60 * GB), reserve: 1 * GB);
            Assert.AreEqual(0, g.LiveNativeBytes);
            g.Admit(2 * GB);
            Assert.AreEqual(2 * GB, g.LiveNativeBytes);
            g.Release(2 * GB);
            Assert.AreEqual(0, g.LiveNativeBytes);
        }

        [TestMethod]
        public void Admit_EvictsGlobalOldest_AcrossInstances()
        {
            var fs = new FakeSampler(60 * GB);   // generous while filling
            var g = Gov(fs, reserve: 2 * GB);
            var a = new FakeCache(g, "A");
            var b = new FakeCache(g, "B");
            for (int i = 0; i < 5; i++) a.Add(1 * GB, touchTick: 100 + i);   // A is older
            for (int i = 0; i < 5; i++) b.Add(1 * GB, touchTick: 200 + i);   // B is newer

            fs.Avail = 2 * GB; g.ForceSample();   // now tight: a new admit must evict exactly one span

            g.Admit(1 * GB);

            Assert.AreEqual(4, a.SlotCount, "the OLDER instance should have lost exactly one slot");
            Assert.AreEqual(5, b.SlotCount, "the newer instance should be untouched");
        }

        [TestMethod]
        public void Tick_ShrinksWhenAvailBelowReserve_AndHonoursFloor()
        {
            var fs = new FakeSampler(60 * GB);
            var g = Gov(fs, reserve: 2 * GB);
            var a = new FakeCache(g, "A");
            for (int i = 0; i < 10; i++) a.Add(1 * GB, touchTick: 100 + i);   // 10 GB

            fs.Avail = 512L * 1024 * 1024;   // 0.5 GB, far below reserve
            g.Tick();

            Assert.AreEqual(8, a.SlotCount, "should have shed just enough to reach the reserve (2 slots)");
            Assert.IsTrue(a.SlotCount >= MemoryGovernor.FloorSlots, "the floor must be honoured");
        }

        //Windows counts its cached file data as in use, yet gives it up first when a process needs memory: a file
        //cache full of earlier work's data must not hold the decode cache down (2026-10-09: 31 GB of stale cache
        //held it at its floor for nine hours). Cached file data is not commit, though: the commit headroom still binds.
        [TestMethod]
        public void FileCacheAboveTheReserve_IsHeadroom()
        {
            var fs = new FakeSampler(60 * GB);
            var g = Gov(fs, reserve: 2 * GB);
            var a = new FakeCache(g, "A");
            for (int i = 0; i < 5; i++) a.Add(1 * GB, touchTick: 100 + i);

            //free memory at the reserve, 10 GB of file cache: an admit takes from the cache, evicting nothing
            fs.Avail = 2 * GB; fs.FileCache = 10 * GB; g.ForceSample();
            g.Admit(1 * GB);
            Assert.AreEqual(5, a.SlotCount, "the file cache above the reserve should have made room");

            //a file cache no bigger than the reserve isn't counted: the same admit evicts, as before
            fs.FileCache = 2 * GB; g.ForceSample();
            g.Admit(1 * GB);
            Assert.AreEqual(4, a.SlotCount, "with no reclaimable cache the admit should evict one span");

            //a big file cache with no commit headroom left: commit binds, the admit evicts
            fs.FileCache = 10 * GB; fs.AvailPageFile = 2 * GB; g.ForceSample();
            g.Admit(1 * GB);
            Assert.AreEqual(3, a.SlotCount, "the commit headroom should still bind");
        }

        //Free memory may dip to half the reserve while Windows trims its cache. With no cache to take (or no commit
        //to hold it in), that floor stays where it is and anything under it is shed.
        [TestMethod]
        public void BelowHalfTheReserve_Sheds_WhenThereIsNoFileCacheToTake()
        {
            var fs = new FakeSampler(60 * GB);
            var g = Gov(fs, reserve: 4 * GB);
            var a = new FakeCache(g, "A");
            for (int i = 0; i < 10; i++) a.Add(1 * GB, touchTick: 100 + i);

            fs.Avail = 2 * GB; fs.FileCache = 20 * GB;
            g.Tick();
            Assert.AreEqual(10, a.SlotCount, "at half the reserve, with cache to reclaim, nothing should be shed");

            //a file cache no bigger than the reserve: nothing to gain by going lower
            fs.Avail = 5 * GB; g.Tick();   //memory free again: the floor is back at half the reserve
            fs.Avail = 1 * GB; fs.FileCache = 4 * GB;
            g.Tick();
            Assert.AreEqual(2 * GB, g.FreeFloorBytes, "with no file cache above the reserve the floor should stay at half the reserve");
            Assert.AreEqual(7, a.SlotCount, "1 GB free against a 4 GB reserve: 3 GB shed");

            //a big file cache but no commit to grow into: the same
            fs.FileCache = 20 * GB; fs.AvailPageFile = 4 * GB;
            for (int i = 0; i < 4; i++) g.Tick();
            Assert.AreEqual(2 * GB, g.FreeFloorBytes, "with no commit headroom the floor should stay at half the reserve");
        }

        //2026-12-15: 32 GB of another program's cached file data sat resident, the mount's own loading had taken free
        //memory to 1.7 GB (under half the 5.1 GB reserve), and Windows, which trims its cache only for a process that
        //takes memory at about that level, did nothing while the governor waited for more to be free. The decode cache
        //sat at its floor. The floor of free memory now goes down a step a tick until the caches can take some, and
        //stays down while the file cache pays for what they take.
        [TestMethod]
        public void AFileCacheWindowsIsNotTrimming_LowersTheFreeFloor_AndTheCachesGrowIntoIt()
        {
            const long MB = 1L << 20;
            var fs = new FakeSampler(60 * GB);
            var g = Gov(fs, reserve: 4 * GB);   //floor of free memory 2 GB, lowered 0.5 GB at a time to 0.5 GB
            var a = new FakeCache(g, "A");
            for (int i = 0; i < 4; i++) a.Add(256 * MB, touchTick: 100 + i);   //the 1 GB byte floor
            Assert.AreEqual(2 * GB, g.FreeFloorBytes);

            fs.Avail = 1536 * MB; fs.FileCache = 29 * GB;
            g.Tick();
            Assert.AreEqual(1536 * MB, g.FreeFloorBytes, "held at the floor with a file cache that isn't shrinking: one step down");
            g.Tick();
            Assert.AreEqual(1 * GB, g.FreeFloorBytes, "still held: another step");
            g.Tick();
            Assert.AreEqual(1 * GB, g.FreeFloorBytes, "free memory is above the floor now: the caches can take some, no further");

            //the caches take what the floor allows; Windows trims its file cache for it, so free memory comes back
            long touch = 1000;
            for (int round = 0; round < 12; round++)
            {
                a.Add(256 * MB, touch++); a.Add(256 * MB, touch++);
                fs.FileCache -= 512 * MB; fs.Avail = 1792 * MB;
                g.Tick();
            }
            Assert.AreEqual(4 + 24, a.SlotCount, "nothing should have been shed while the file cache paid");
            Assert.AreEqual(0, g.OverReserveAdmits, "and every span should have fitted");
            Assert.AreEqual(1 * GB, g.FreeFloorBytes, "the floor stays where Windows lets go");

            //with little left to gain (here: commit), the floor stays where it got to. Putting it back would shed
            //what was just taken, which frees commit, which starts it all again: the first live run did that five times
            fs.AvailPageFile = 4 * GB + 256 * MB;
            for (int i = 0; i < 3; i++) g.Tick();
            Assert.AreEqual(1 * GB, g.FreeFloorBytes, "nothing more to gain is no reason to put the floor back");
            Assert.AreEqual(4 + 24, a.SlotCount, "nor to shed anything");
            fs.AvailPageFile = long.MaxValue;

            //the reserve is still kept: once the file cache is no bigger than the reserve, free memory alone counts
            fs.FileCache = 4 * GB;
            g.Tick();
            Assert.AreEqual(4 + 24 - 9, a.SlotCount, "1.75 GB free and no file cache above the 4 GB reserve: 2.25 GB shed");

            //and when memory is free again the floor is back at half the reserve
            fs.Avail = 4 * GB;
            g.Tick();
            Assert.AreEqual(2 * GB, g.FreeFloorBytes, "with the reserve free again the floor should be back at half the reserve");
        }

        //Lowering the floor takes a machine's free memory down for a while. With a small reserve the steps are small,
        //so "two steps' worth to gain" would be met by a few hundred megabytes of file cache: not worth it under 1 GB.
        [TestMethod]
        public void LessThanAGigabyteToGain_IsNotWorthLoweringTheFloorFor()
        {
            const long MB = 1L << 20;
            var fs = new FakeSampler(60 * GB);
            var g = Gov(fs, reserve: 1 * GB);   //floor of free memory 512 MB, steps of 128 MB
            var a = new FakeCache(g, "A");
            for (int i = 0; i < 4; i++) a.Add(256 * MB, touchTick: 100 + i);

            fs.Avail = 512 * MB; fs.FileCache = 2 * GB + 256 * MB;   //768 MB to gain: six steps' worth, under a gigabyte
            for (int i = 0; i < 4; i++) g.Tick();
            Assert.AreEqual(512 * MB, g.FreeFloorBytes, "768 MB of file cache to gain should not lower the floor");

            fs.FileCache = 2 * GB + 512 * MB;                         //1 GB to gain
            g.Tick();
            Assert.AreEqual(384 * MB, g.FreeFloorBytes, "a gigabyte to gain should");
        }

        //A file cache in use is not given up: Windows finds the memory by paging other programs out, which the reserve
        //exists to prevent. It shows as pages written to the paging file while the caches grow with the floor down.
        //A step's worth of each within a minute puts the floor back, and it is tried again only after a wait that
        //grows with each failure.
        [TestMethod]
        public void WindowsPagingProgramsOut_EndsTheLowering_AndItIsTriedAgainLater()
        {
            const long MB = 1L << 20;
            long clock = 1_000_000;
            var fs = new FakeSampler(60 * GB) { PageFilePagesWritten = uint.MaxValue - 1000 };   //Windows' count is about to wrap
            var g = Gov(fs, reserve: 8 * GB);   //floor of free memory 4 GB, lowered 1 GB at a time
            g.Clock = () => clock;
            var a = new FakeCache(g, "A");
            long touch = 100;
            for (int i = 0; i < 12; i++) a.Add(256 * MB, touch++);   //3 GB

            fs.Avail = 4 * GB; fs.FileCache = 30 * GB;
            g.Tick();
            Assert.AreEqual(3 * GB, g.FreeFloorBytes, "held at the floor: one step down");

            //in each of three seconds the caches take 512 MB and 400 MB goes to the paging file
            void ASecondOfPaging() { clock += 1000; a.Add(256 * MB, touch++); a.Add(256 * MB, touch++); fs.WritesToThePagingFile(400 * MB); g.Tick(); }
            ASecondOfPaging(); ASecondOfPaging();
            Assert.AreEqual(3 * GB, g.FreeFloorBytes, "800 MB written is under a step's worth");
            ASecondOfPaging();
            Assert.AreEqual(4 * GB, g.FreeFloorBytes, "1.5 GB taken and 1.2 GB written to the paging file within a minute: the floor should be back at half the reserve");
            Assert.AreEqual(12 + 6, a.SlotCount, "free memory is at that floor, so nothing is shed");

            g.Tick();
            Assert.AreEqual(4 * GB, g.FreeFloorBytes, "and it should not be lowered again at once");
            clock += 10 * 60_000 - 1; g.Tick();
            Assert.AreEqual(4 * GB, g.FreeFloorBytes, "nor a moment before ten minutes are up");
            clock += 2; g.Tick();
            Assert.AreEqual(3 * GB, g.FreeFloorBytes, "after ten minutes it is tried again");

            //a second failure waits three times as long
            ASecondOfPaging(); ASecondOfPaging(); ASecondOfPaging();
            Assert.AreEqual(4 * GB, g.FreeFloorBytes, "the second try should have ended like the first");
            clock += 10 * 60_000 + 1; g.Tick();
            Assert.AreEqual(4 * GB, g.FreeFloorBytes, "ten minutes is not enough the second time");
            clock += 20 * 60_000; g.Tick();
            Assert.AreEqual(3 * GB, g.FreeFloorBytes, "thirty minutes is");

            //paging spread thin is the machine's ordinary business: with the caches taking 1.25 GB a minute,
            //400 MB a minute to the paging file for five minutes ends nothing
            for (int second = 1; second <= 300; second++)
            {
                clock += 1000;
                if (second % 60 == 30) fs.WritesToThePagingFile(400 * MB);
                if (second % 12 == 0) a.Add(256 * MB, touch++);
                g.Tick();
            }
            Assert.AreEqual(3 * GB, g.FreeFloorBytes, "under a step's worth written in any one minute should leave the floor lowered");
            Assert.AreEqual(12 + 12 + 25, a.SlotCount, "and nothing should have been shed");
        }

        //2026-12-18, the golden gz leg: a quarter of an hour after the floor went down, with the caches at what commit
        //allowed, Windows wrote 1.8 GB to the paging file in 90 s (its modified list, filled when memory was short at
        //the start). No memory was being found for the caches then, so it is no reason to put the floor back.
        [TestMethod]
        public void PagingWhileTheCachesAreNotGrowing_IsNoReasonToEndTheLowering()
        {
            const long MB = 1L << 20;
            long clock = 1_000_000;
            var fs = new FakeSampler(60 * GB);
            var g = Gov(fs, reserve: 8 * GB);   //floor of free memory 4 GB, lowered 1 GB at a time
            g.Clock = () => clock;
            var a = new FakeCache(g, "A");
            long touch = 100;
            for (int i = 0; i < 12; i++) a.Add(256 * MB, touch++);

            fs.Avail = 4 * GB; fs.FileCache = 30 * GB;
            g.Tick();
            Assert.AreEqual(3 * GB, g.FreeFloorBytes, "held at the floor: one step down");

            //commit is used up: the caches stay as they are, give or take a span
            fs.AvailPageFile = 8 * GB; fs.Avail = 3500 * MB;
            for (int second = 1; second <= 90; second++)
            {
                clock += 1000;
                fs.WritesToThePagingFile(20 * MB);
                if (second % 30 == 0) a.Add(256 * MB, touch++);
                g.Tick();
                Assert.AreEqual(3 * GB, g.FreeFloorBytes, $"second {second}: 1.8 GB written out while the caches took almost nothing should leave the floor lowered");
            }
        }

        //2026-12-18, the golden zst leg once compressed input was read a span at a time: in the 19 s after the floor
        //reached its lowest the caches took 2 GB, out of memory the mount had just freed and Windows' modified list as
        //much as out of the file cache, which had given 0.4 GB by then. Nothing was written to the paging file. Judged
        //by the file cache's share of what the caches took, that ended a lowering that was working.
        [TestMethod]
        public void CachesGrowingFasterThanTheFileCacheShrinks_IsNoReasonToEndTheLowering()
        {
            const long MB = 1L << 20;
            long clock = 1_000_000;
            var fs = new FakeSampler(60 * GB);
            var g = Gov(fs, reserve: 8 * GB);   //floor of free memory 4 GB; the lowest 1 GB
            g.Clock = () => clock;
            var a = new FakeCache(g, "A");
            long touch = 100;
            for (int i = 0; i < 12; i++) a.Add(256 * MB, touch++);

            fs.Avail = 1100 * MB; fs.FileCache = 30 * GB;
            g.Tick(); g.Tick(); g.Tick();
            Assert.AreEqual(1 * GB, g.FreeFloorBytes, "three steps down, to an eighth of the reserve");
            int slots = a.SlotCount;

            //twenty seconds: memory keeps turning up, the caches take 256 MB of it a second, the file cache gives 16 MB
            fs.Avail = 1400 * MB;
            for (int second = 1; second <= 20; second++)
            {
                clock += 1000;
                fs.FileCache -= 16 * MB;
                g.Tick();
                a.Add(256 * MB, touch++);
                Assert.AreEqual(1 * GB, g.FreeFloorBytes, $"second {second}: 5 GB taken against 0.3 GB of file cache given, and nothing paged out, should leave the floor lowered");
            }
            Assert.AreEqual(slots + 20, a.SlotCount, "and nothing should have been shed");
            Assert.AreEqual(0, g.OverReserveAdmits, "and every span should have fitted");
        }

        //If free memory stays at the lowest floor and the file cache doesn't go down, Windows isn't trimming at all:
        //the floor goes back to half the reserve and the caches shed to it, as they always did.
        [TestMethod]
        public void FreeMemoryStuckAtTheLowestFloor_EndsTheLowering_AndTheCachesShedBack()
        {
            const long MB = 1L << 20;
            long clock = 1_000_000;
            var fs = new FakeSampler(60 * GB);
            var g = Gov(fs, reserve: 8 * GB);   //floor of free memory 4 GB; the lowest 1 GB
            g.Clock = () => clock;
            var a = new FakeCache(g, "A");
            for (int i = 0; i < 12; i++) a.Add(256 * MB, touchTick: 100 + i);   //3 GB

            fs.Avail = 1100 * MB; fs.FileCache = 30 * GB;
            g.Tick(); g.Tick(); g.Tick();
            Assert.AreEqual(1 * GB, g.FreeFloorBytes, "three steps down, to an eighth of the reserve");
            Assert.AreEqual(4, a.SlotCount, "that far under the first steps, the caches shed to the 1 GB they always keep, as before");

            g.Tick();   //the two minutes start here
            for (int i = 0; i < 119; i++) { clock += 1000; g.Tick(); }
            Assert.AreEqual(1 * GB, g.FreeFloorBytes, "it waits two minutes at the lowest floor for Windows to trim");

            clock += 1000; g.Tick();
            Assert.AreEqual(4 * GB, g.FreeFloorBytes, "two minutes at the lowest floor and no file cache given: back to half the reserve");
            Assert.AreEqual(4, a.SlotCount);
        }

        //Windows trims its file cache in small passes when the caches take memory slowly. Beside a golden run on
        //2026-12-17 (32-37 GB of another program's file cache held resident) it gave 50-110 MB every 5 s or so, 0.3 GB
        //a minute at its slowest, with free memory at the lowest floor between passes. Judged tick by tick that looked
        //like "not trimming": three legs of four gave the lowering up while it was working, shed 1.8 GB and waited
        //ten minutes. What counts is the file cache over two minutes.
        [TestMethod]
        public void AFileCacheTrimmedSlowly_KeepsTheLoweredFloor()
        {
            const long MB = 1L << 20;
            long clock = 1_000_000;
            var fs = new FakeSampler(60 * GB);
            var g = Gov(fs, reserve: 8 * GB);   //floor of free memory 4 GB; the lowest 1 GB; a quarter step is 256 MB
            g.Clock = () => clock;
            var a = new FakeCache(g, "A");
            long touch = 100;
            for (int i = 0; i < 12; i++) a.Add(256 * MB, touch++);

            fs.Avail = 1100 * MB; fs.FileCache = 30 * GB;
            g.Tick(); g.Tick(); g.Tick();
            Assert.AreEqual(1 * GB, g.FreeFloorBytes, "three steps down, to an eighth of the reserve");
            int slots = a.SlotCount;

            //ten minutes: every fifth second Windows gives 32 MB of file cache and the caches take it; free memory
            //never leaves the floor. No one tick sees a quarter step given; any two minutes see 768 MB
            for (int second = 1; second <= 600; second++)
            {
                clock += 1000;
                if (second % 5 == 0) { fs.FileCache -= 32 * MB; a.Add(32 * MB, touch++); slots++; }
                g.Tick();
                Assert.AreEqual(1 * GB, g.FreeFloorBytes, $"second {second}: a file cache that is going down, however slowly, should keep the floor lowered");
            }
            Assert.AreEqual(slots, a.SlotCount, "and nothing should have been shed");
            Assert.AreEqual(0, g.OverReserveAdmits, "and every span should have fitted");

            //it stops giving: two minutes later the lowering ends
            for (int second = 1; second <= 240 && g.FreeFloorBytes == 1 * GB; second++) { clock += 1000; g.Tick(); }
            Assert.AreEqual(4 * GB, g.FreeFloorBytes, "once the file cache stops going down the floor should go back within a few minutes");
        }

        //Two spans a stream is no floor for concurrent readers: on 2026-10-09 the golden bzip2 leg's 16 readers spent
        //eight hours evicting each other's spans from 16 MB of cache. The reserve sheds only down to the byte floor,
        //and at the floor new spans replace the oldest instead of growing the cache.
        [TestMethod]
        public void Reserve_ShedsOnlyToTheByteFloor()
        {
            const long MB = 1L << 20;
            var fs = new FakeSampler(60 * GB);
            var g = Gov(fs, reserve: 2 * GB);
            Assert.AreEqual(1 * GB, g.FloorBytes, "a 64th of the 64 GB fake machine");
            var a = new FakeCache(g, "A");
            for (int i = 0; i < 48; i++) a.Add(64 * MB, touchTick: 100 + i);   //3 GB

            fs.Avail = 0;
            g.Tick();
            Assert.AreEqual(16, a.SlotCount, "with no memory at all the tick should shed to the 1 GB floor, not to two spans");

            //spans 132-147 survived; the first new span goes over the floor, each later one replaces the oldest
            for (int i = 0; i < 8; i++) a.Add(64 * MB, touchTick: 1000 + i);
            Assert.AreEqual(17, a.SlotCount, "at the floor each new span should replace the oldest");
            Assert.AreEqual(139, a.OldestTouchTick, "spans 132-138 should have been the ones replaced");
        }

        [TestMethod]
        public void Cap_IsEnforced()
        {
            var fs = new FakeSampler(60 * GB);   // avail never binding; only the cap governs
            var g = Gov(fs, reserve: 1 * GB, cap: 3 * GB);   // 3 slots of 1 GB
            var a = new FakeCache(g, "A");
            for (int i = 0; i < 6; i++) a.Add(1 * GB, touchTick: 100 + i);

            Assert.AreEqual(3, a.SlotCount, "the cap should cap the slot count");
            Assert.IsTrue(g.LiveNativeBytes <= 3 * GB, "total cached must not exceed the cap");
        }

        [TestMethod]
        public void OverReserve_WhenEverythingAtFloor_AdmitsAnyway()
        {
            var fs = new FakeSampler(60 * GB);
            var g = Gov(fs, reserve: 2 * GB);
            var a = new FakeCache(g, "A");
            a.Add(1 * GB, 1); a.Add(1 * GB, 2);   // exactly the floor

            fs.Avail = 512L * 1024 * 1024; g.ForceSample();
            long before = g.OverReserveAdmits;

            g.Admit(1 * GB);   // nothing evictable (at floor) -> must admit anyway rather than stall a reader

            Assert.IsTrue(g.OverReserveAdmits > before, "an unmet admit at the floor should be counted");
            Assert.AreEqual(3 * GB, g.LiveNativeBytes, "the admit still succeeded");
        }
    }
}
