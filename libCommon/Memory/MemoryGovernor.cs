using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime;
using System.Threading;
using libCommon.Logging;
using Serilog;

namespace libCommon.Memory
{
    /// <summary>A cache that lets the governor account and shed its memory. Implemented by CachingStream.</summary>
    public interface IGovernedCache
    {
        string Name { get; }
        long CachedBytes { get; }
        int SlotCount { get; }
        /// <summary>Tick of the least-recently-touched slot (Environment.TickCount64); long.MaxValue when empty.</summary>
        long OldestTouchTick { get; }
        /// <summary>Evict LRU-tail slots until at least <paramref name="wantBytes"/> is freed or the instance
        /// hits its floor. Takes ONLY this instance's own lock. Returns false if nothing was evictable.</summary>
        bool TryEvict(long wantBytes, out long freedBytes);
    }

    /// <summary>
    /// Process-wide memory manager for the decoded-span caches. Grows the caches until the machine's
    /// headroom - available physical memory plus the file cache Windows would give up (see Headroom) - falls
    /// to a reserve, and sheds globally-oldest spans when anything else (7-Zip MFT parses, another process, a
    /// second mount) needs memory. Replaces the old "¼ of total RAM, split evenly per partition" budget, which
    /// ignored what was actually free and never shrank.
    ///
    /// Lock ordering: <c>registryLock &gt; any IGovernedCache instance lock</c>. The governor takes an
    /// instance lock only inside TryEvict, and only while holding registryLock. An instance never calls a
    /// governor method that can take registryLock (Admit/Register/Unregister/Tick) while holding its own
    /// lock; only the Interlocked counters (Release/CountHit/...) are safe under an instance lock.
    /// </summary>
    public sealed class MemoryGovernor
    {
        public const int FloorSlots = 2;    // every instance keeps at least this many spans, even under the cap
        const long StaleMs = 3000;          // a sample older than this is refreshed before an admit decision
        const long EvictBatchBytes = 64L * 1024 * 1024;

        readonly Func<long, MemorySample?> sampler;
        long reserveBytes;
        long cacheCapBytes;
        long floorBytes;
        string configSource = "default (8% RAM)";
        bool measured = true;

        long liveNativeBytes;               // reserved-but-not-yet-freed native cache bytes (Interlocked)
        volatile MemorySample lastSample;

        // How far free physical memory may be taken below half the reserve while Windows gives its file cache up
        // for it (see AdjustFreeFloor). 0 otherwise. Read by every admit, written by the tick.
        long freeFloorLowering;
        readonly object freeFloorGate = new();          // the tick's own state below (two ticks can overlap)
        MemorySample? freeFloorJudgedSample;
        long fileCacheAtLastTick = -1;
        long sincePagesWritten, sinceLive, sinceTick;            // the paging file's write count and the caches' size when the watch on them began, and when
        bool atLowestFloorWatching;                              // a window is open on the file cache at the lowest floor
        long atLowestFloorSinceTick, atLowestFloorFileCache;     // when it opened, and the file cache then
        long lowerNoSoonerThanTick = long.MinValue;
        long waitAfterGivingUpMs = FirstWaitAfterGivingUpMs;
        const long FirstWaitAfterGivingUpMs = 10 * 60_000, LongestWaitAfterGivingUpMs = 3 * 60 * 60_000;
        const long PagingWindowMs = 60_000;
        const long StuckAtLowestFloorMs = 120_000;

        /// <summary>Test seam: the clock the free-floor logic waits by.</summary>
        internal Func<long> Clock = () => Environment.TickCount64;

        /// <summary>How low the caches may take free physical memory at the moment: half the reserve, or less while
        /// Windows is giving its file cache up (see <see cref="AdjustFreeFloor"/>).</summary>
        public long FreeFloorBytes => reserveBytes / 2 - Volatile.Read(ref freeFloorLowering);

        readonly object registryLock = new();
        readonly List<WeakReference<IGovernedCache>> registry = new();
        Timer? timer;
        readonly bool autoTick = true;   //false in tests so Tick() is driven deterministically

        // report counters (Interlocked), snapshotted and reset each emitted line
        long hits, misses, redecodes, evictions, evictedBytes, overReserveAdmits;
        long lastReportTick;
        string lastState = "";
        int lastGen2;

        public long ReserveBytes => reserveBytes;
        public long CacheCapBytes => cacheCapBytes;
        public long LiveNativeBytes => Interlocked.Read(ref liveNativeBytes);
        public long OverReserveAdmits => Interlocked.Read(ref overReserveAdmits);

        /// <summary>
        /// What the caches keep however short memory is: the reserve never sheds them below this. Two spans a stream
        /// is no floor for concurrent readers - on 2026-10-09 the golden bzip2 leg's 16 readers spent eight hours with
        /// 16 MB of cache, evicting each other's spans between reads, so nearly every read decoded its span again and
        /// the leg never finished. A 64th of RAM (1 GiB on a 64 GB box; 64 MiB to 1 GiB) holds two 32 MB zstd spans
        /// for each of 16 readers, and thousands of bzip2 blocks. Only the explicit cache cap goes below it.
        /// </summary>
        public long FloorBytes => floorBytes;

        public MemoryGovernor(Func<long, MemorySample?> sampler, long reserveBytes, long cacheCapBytes)
        {
            this.sampler = sampler;
            var s = sampler(0) ?? new MemorySample { TotalPhys = 4L << 30, AvailPhys = 2L << 30, AvailPageFile = long.MaxValue, LiveNativeAtSample = 0, Tick = Environment.TickCount64 };
            lastSample = s;
            long total = Math.Max(s.TotalPhys, 1L << 30);
            this.reserveBytes = reserveBytes > 0 ? Clamp(reserveBytes, total) : DefaultReserve(total);
            this.cacheCapBytes = cacheCapBytes > 0 ? cacheCapBytes : long.MaxValue;
            if (!Environment.Is64BitProcess) this.cacheCapBytes = Math.Min(this.cacheCapBytes, 512L << 20);
            floorBytes = Floor(total, this.cacheCapBytes);
            lastReportTick = Environment.TickCount64;
            lastGen2 = GC.CollectionCount(2);
        }

        internal MemoryGovernor(Func<long, MemorySample?> sampler, long reserveBytes, long cacheCapBytes, bool autoTick)
            : this(sampler, reserveBytes, cacheCapBytes) => this.autoTick = autoTick;

        /// <summary>Test seam: refresh the memory sample without the shrink/report a full Tick does.</summary>
        internal void ForceSample() => RefreshSample();

        /// <summary>Test seam: the next this-many native allocations under this governor fail as if the machine were
        /// out of memory.</summary>
        internal int FailAllocations;

        static long DefaultReserve(long total) => Clamp(Math.Max(1L << 30, total * 8 / 100), total);
        static long Clamp(long reserve, long total) => Math.Clamp(reserve, 256L << 20, total * 90 / 100);
        //at most half a cap, so the cap can still make room under itself
        static long Floor(long total, long cap) => Math.Min(Math.Clamp(total / 64, 64L << 20, 1L << 30), cap / 2);

        static MemoryGovernor? theDefault;
        public static MemoryGovernor Default => theDefault ??= new MemoryGovernor(live => Win32MemorySampler.TrySample(live), 0, 0);

        /// <summary>Apply CLI/env overrides to the process governor and log the startup line. Call once,
        /// before any cache is constructed.</summary>
        public static void Configure(long? reserveMb, long? cacheCapMb, string source)
        {
            var g = Default;
            var s = g.lastSample;
            long total = Math.Max(s.TotalPhys, 1L << 30);
            if (reserveMb is long rmb && rmb > 0) { g.reserveBytes = Clamp(rmb << 20, total); g.configSource = source; }
            if (cacheCapMb is long cmb && cmb > 0) g.cacheCapBytes = cmb << 20;
            if (!Environment.Is64BitProcess) g.cacheCapBytes = Math.Min(g.cacheCapBytes, 512L << 20);
            g.floorBytes = Floor(total, g.cacheCapBytes);
            TelemetryLog.Logger.Information($"MEM governor: total {Fmt(total)}, reserve {Fmt(g.reserveBytes)} ({g.configSource}), cache cap {(g.cacheCapBytes == long.MaxValue ? "none" : Fmt(g.cacheCapBytes))}, floor {Fmt(g.floorBytes)}, tick 1s");
        }

        public void Register(IGovernedCache cache)
        {
            lock (registryLock)
            {
                registry.Add(new WeakReference<IGovernedCache>(cache));
                if (autoTick)
                    timer ??= new Timer(_ => { try { Tick(); } catch (Exception ex) { Log.Debug($"MEM governor tick failed: {ex.Message}"); } },
                                        null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
            }
        }

        public void Unregister(IGovernedCache cache)
        {
            lock (registryLock)
            {
                registry.RemoveAll(w => !w.TryGetTarget(out var t) || ReferenceEquals(t, cache));
            }
        }

        // ---- admission -------------------------------------------------------------------------------

        /// <summary>Reserve <paramref name="bytes"/> of cache memory, evicting globally-oldest spans first
        /// if the machine is near its reserve. Never throws and never blocks a reader indefinitely: if
        /// everything is at its floor it admits anyway (over-reserve) rather than stall a serving read.</summary>
        public void Admit(long bytes)
        {
            if (bytes <= 0) return;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                long live = Interlocked.Read(ref liveNativeBytes);
                var s = lastSample;
                if (!measured || Environment.TickCount64 - s.Tick > StaleMs) break;   // stale/unmeasured -> slow path
                long availEst = Headroom(s) - (live - s.LiveNativeAtSample);
                bool fits = availEst - bytes >= reserveBytes && live + bytes <= cacheCapBytes;
                if (!fits) break;
                if (Interlocked.CompareExchange(ref liveNativeBytes, live + bytes, live) == live) return;
                // lost the race; retry the fast path a few times before falling back
            }
            AdmitSlow(bytes);
        }

        void AdmitSlow(long bytes)
        {
            lock (registryLock)
            {
                RefreshSampleIfStale();
                while (!FitsUnderLock(bytes))
                {
                    //the cap is the user's hard limit; the reserve sheds only down to the floor
                    long keep = Interlocked.Read(ref liveNativeBytes) + bytes > cacheCapBytes ? 0 : floorBytes;
                    if (!EvictGlobalOldest(Math.Min(DeficitFor(bytes), EvictBatchBytes), keep, out long freed) || freed == 0)
                    {
                        Interlocked.Increment(ref overReserveAdmits);
                        break;   // nothing left to evict (all at floor) - admit anyway, never stall a reader
                    }
                }
                Interlocked.Add(ref liveNativeBytes, bytes);
            }
        }

        bool FitsUnderLock(long bytes)
        {
            long live = Interlocked.Read(ref liveNativeBytes);
            if (live + bytes > cacheCapBytes) return false;
            if (!measured) return true;
            var s = lastSample;
            long availEst = Headroom(s) - (live - s.LiveNativeAtSample);
            return availEst - bytes >= reserveBytes;
        }

        long DeficitFor(long bytes)
        {
            long live = Interlocked.Read(ref liveNativeBytes);
            var s = lastSample;
            long availDeficit = measured ? reserveBytes - (Headroom(s) - (live - s.LiveNativeAtSample) - bytes) : 0;
            long capDeficit = (live + bytes) - cacheCapBytes;
            return Math.Max(Math.Max(availDeficit, capDeficit), 1);
        }

        public void Release(long bytes)
        {
            if (bytes != 0) Interlocked.Add(ref liveNativeBytes, -bytes);
        }

        /// <summary>
        /// What the caches may count on: free physical memory, plus Windows' file cache above a floor of the reserve.
        /// Windows counts its cached file data as in use rather than available, but gives it up first when a process
        /// needs memory - measured 2026-10-09: 26 GB allocated against a 20 GB stale cache shrank the cache to 8.6 GB,
        /// a 6 GB block idle for 90 s stayed resident, and nothing went to the pagefile. Counting only free memory, a
        /// cache full of earlier work's data (an overnight suite run left 31 GB) held the decode cache at its floor and
        /// the golden bzip2 leg ran nine hours without finishing.
        ///
        /// Never more than the commit headroom (cached file data is not commit; our blocks are). And free physical
        /// memory itself may dip only to a floor, because Windows gives its cache up only to a process that takes
        /// memory while little is free: half the reserve, or lower while that proves to be what it takes (see
        /// <see cref="AdjustFreeFloor"/>). If Windows won't let go - a cache in active use - the caches shed back to
        /// the floor. With no file cache above the reserve this is the free memory, as before.
        /// </summary>
        long Headroom(MemorySample s)
        {
            long reclaimableFileCache = Math.Max(0, s.FileCache - reserveBytes);
            long physicalFloorAllowance = reserveBytes - reserveBytes / 2 + Volatile.Read(ref freeFloorLowering);
            return Math.Min(Math.Min(s.AvailPhys + reclaimableFileCache, s.AvailPageFile), s.AvailPhys + physicalFloorAllowance);
        }

        /// <summary>
        /// Lowers the floor of free physical memory, a step at a time, while that floor is all that holds the caches
        /// back from a file cache Windows isn't giving up, and puts it back when lowering it doesn't pay.
        ///
        /// Why: half the reserve was meant to be low enough that Windows trims its cache (the 2026-10-09 probe saw it
        /// keep 4-5 GB free on a 64 GB box, but that was Windows keeping up with a process allocating a gigabyte a
        /// second). Left alone it trims only once about 1 GB is free on that box, measured 2026-12-16 against 25-30 GB
        /// of resident file cache. Above that it does nothing, and the governor, wanting 2.56 GB free before it grew,
        /// took nothing: each waited for the other. On 2026-12-15, with 32 GB of another program's cached file data
        /// resident, the golden bzip2 leg's cache sat at its 1 GiB floor until the file cache was pushed out by hand.
        /// Rebuilt on 2026-12-16, the cache stuck at 4.5 GB, evicting 2-3 GB every 30 s, with 23 GB of idle file
        /// cache and 8.5 GB of commit beside it.
        ///
        /// So the level at which Windows lets go is found, not assumed. While free memory is at the floor, the file
        /// cache is not shrinking, and there is cache and commit to grow into (two steps' worth), the floor goes down
        /// an eighth of the reserve at a time, to an eighth of the reserve at the lowest (654 MB of 5.11 GB: three
        /// steps, 20 s or so). Two things end it. The caches taking an eighth of the reserve within a minute in
        /// which Windows writes as much to the paging file: it is paging programs out to feed them (a file cache in
        /// use is not given up), the harm the reserve exists to prevent. And a file cache that gives under a quarter
        /// step in two minutes at the lowest floor: it isn't being trimmed at all. Either way the floor returns to
        /// half the reserve, the caches shed back to it, and the next try waits: 10 minutes, three times as long
        /// after each failure, 3 hours at most.
        /// Otherwise the floor stays down until the reserve's worth of memory is free again, also when there is
        /// nothing more to gain: the reserve is then kept as idle file cache, of which Headroom still counts only
        /// what is above the reserve.
        ///
        /// With it, in the rebuilt case (2026-12-17): 3.75 to 7.6 GB of cache in 67 s and 8 GB a minute later, where
        /// commit stopped it; in those 67 s the file cache gave 3.3 GB and free memory fell 1.5 GB. The cost: free
        /// memory is at about 1 GB while the caches grow, a level at which Windows trims programs' working sets as
        /// well as its cache. How much it took from them the runs don't show (the file cache and free memory together
        /// gave more than the caches took).
        ///
        /// And beside the golden quartet (2026-12-18; before each leg another process read 35-37 GB into the file
        /// cache and held it, leaving 4.7 GB free): the floor was down within 40 s of each mount and the cache at
        /// 12 GB after 4 to 11 minutes, then at the 14-15 GB that commit allowed, as in a clean run. That is all this
        /// does. The legs were still slower than clean ones (xz 64 min against 45, zst 3 h 11 against 29 min): the
        /// 15-16 GB of file cache left resident kept Windows' standby list at 4 GB, where a clean run has 14, so the
        /// compressed image came off the disk (zst: 35 MB/s at 13 ms a read, the exe on half a core).
        /// </summary>
        void AdjustFreeFloor(MemorySample s)
        {
            lock (freeFloorGate)
            {
                if (ReferenceEquals(s, freeFloorJudgedSample)) return;   //the sampler gave nothing new to judge by
                freeFloorJudgedSample = s;
                long fileCacheBefore = fileCacheAtLastTick < 0 ? s.FileCache : fileCacheAtLastTick;
                fileCacheAtLastTick = s.FileCache;

                long now = Clock();
                long live = Interlocked.Read(ref liveNativeBytes);
                long step = reserveBytes / 8;
                long lowering = freeFloorLowering;
                long floor = reserveBytes / 2 - lowering;
                long lowestFloor = reserveBytes / 2 - 3 * step;
                long slack = Math.Min(128L << 20, step);

                if (s.AvailPhys >= reserveBytes)
                {
                    if (lowering != 0)
                    {
                        waitAfterGivingUpMs = FirstWaitAfterGivingUpMs;   //it did not end in failure
                        SetFreeFloorLowering(0, s, "memory is free again");
                    }
                    atLowestFloorWatching = false;
                    return;
                }

                //Worth going lower for: two steps' worth that the caches could still take if Windows gave its cache
                //up, and a gigabyte at the least (on a machine whose reserve is 1 GiB a step is 128 MB: not worth
                //taking its free memory down to that for). When there is less (the commit headroom is used up, say),
                //the floor stays where it got to: the first version put it back, the caches shed what they had just
                //taken, which freed commit, and it all began again (five rounds in the first live run, each
                //evicting 0.5-1.6 GB).
                long toGain = Math.Min(s.AvailPhys + Math.Max(0, s.FileCache - reserveBytes), s.AvailPageFile) - reserveBytes;
                bool worthLowering = toGain >= Math.Max(2 * step, 1L << 30);
                bool held = s.AvailPhys <= floor + slack;                        //the floor is what holds the caches
                bool cacheShrinking = fileCacheBefore - s.FileCache >= step / 4; //Windows trimmed its cache since the last tick

                if (lowering == 0)
                {
                    if (!worthLowering || !held || cacheShrinking || now < lowerNoSoonerThanTick) return;
                    (sincePagesWritten, sinceLive, sinceTick) = (s.PageFilePagesWritten, live, now);
                    atLowestFloorWatching = false;
                    SetFreeFloorLowering(step, s, "free memory is at the floor and Windows isn't trimming its file cache");
                    return;
                }

                //Is Windows paging programs out to feed the caches? Both halves are seen directly: within one
                //minute with the floor down, the caches take a step's worth and Windows writes a step's worth to
                //the paging file.
                //Until 2026-12-18 it was inferred: of what the caches took beyond the fall in free memory, under
                //half out of the file cache meant "trimming programs". Once compressed input was read a span at a
                //time, the golden zst leg's caches grew 2 GB in the 19 s after the floor reached its lowest: out
                //of memory the mount had just freed and Windows' modified list as much as out of the file cache,
                //which had given 0.4 GB by then. Nothing went to the paging file, and the inference ended a
                //lowering that was working (the caches shed 1.5 GB and the floor stayed up for ten minutes).
                //Why the caches must be growing: in the gz leg of that run Windows wrote 1.8 GB out in 90 s, a
                //quarter of an hour after the floor went down, with the caches at what commit allowed and losing
                //a little. That was its modified list being written, not memory being found for the caches, and
                //putting the floor back would have changed nothing.
                if (s.PageFilePagesWritten >= 0 && sincePagesWritten >= 0)
                {
                    long pagedOut = unchecked((uint)(s.PageFilePagesWritten - sincePagesWritten)) * (long)Environment.SystemPageSize;
                    long taken = live - sinceLive;
                    if (pagedOut >= step && taken >= step)
                    {
                        GiveUpLowering(now, s, $"in {(now - sinceTick) / 1000} s with the floor lowered the caches took {Fmt(taken)} and Windows wrote {Fmt(pagedOut)} to the paging file: it is paging programs out to feed them");
                        return;
                    }
                }
                if (now - sinceTick >= PagingWindowMs || sincePagesWritten < 0)
                {
                    (sincePagesWritten, sinceLive, sinceTick) = (s.PageFilePagesWritten, live, now);
                }

                if (floor > lowestFloor)
                {
                    if (worthLowering && held && !cacheShrinking)
                        SetFreeFloorLowering(lowering + step, s, "free memory is at the floor and Windows still isn't trimming its file cache");
                    return;
                }

                //At the lowest floor: is Windows giving its file cache up at all? Judged over two minutes, not tick
                //by tick. Beside a golden run (2026-12-17) it trimmed in passes of 50-110 MB some 5 s apart, 0.3 GB
                //a minute at its slowest, with free memory at the floor between passes; "five ticks at the floor
                //and under a quarter step given in each" was met in three legs of four while the file cache was
                //going down, and each time the caches shed 1.8 GB and waited ten minutes. The smallest two minutes
                //in those four legs gave 594 MB.
                if (!worthLowering)
                {
                    atLowestFloorWatching = false;   //nothing more to gain: not stuck, and the floor stays
                    return;
                }
                if (!atLowestFloorWatching)
                {
                    (atLowestFloorWatching, atLowestFloorSinceTick, atLowestFloorFileCache) = (true, now, s.FileCache);
                    return;
                }
                if (now - atLowestFloorSinceTick < StuckAtLowestFloorMs) return;
                if (held && atLowestFloorFileCache - s.FileCache < step / 4)
                {
                    GiveUpLowering(now, s, $"free memory is at the lowest floor and the file cache gave {Fmt(Math.Max(0, atLowestFloorFileCache - s.FileCache))} in {(now - atLowestFloorSinceTick) / 1000} s: Windows isn't giving it up");
                }
                else
                {
                    waitAfterGivingUpMs = FirstWaitAfterGivingUpMs;   //it works
                    (atLowestFloorSinceTick, atLowestFloorFileCache) = (now, s.FileCache);
                }
            }
        }

        void GiveUpLowering(long now, MemorySample s, string why)
        {
            lowerNoSoonerThanTick = now + waitAfterGivingUpMs;
            long waitedMin = waitAfterGivingUpMs / 60_000;
            waitAfterGivingUpMs = Math.Min(waitAfterGivingUpMs * 3, LongestWaitAfterGivingUpMs);
            atLowestFloorWatching = false;
            SetFreeFloorLowering(0, s, $"{why}; not trying again for {waitedMin} min");
        }

        void SetFreeFloorLowering(long lowering, MemorySample s, string why)
        {
            long before = FreeFloorBytes;
            Volatile.Write(ref freeFloorLowering, lowering);
            if (TelemetryLog.Enabled)
                TelemetryLog.Logger.Information($"MEM free floor: {Fmt(FreeFloorBytes)} (was {Fmt(before)}): {why} | avail {Fmt(s.AvailPhys)}, file cache {Fmt(s.FileCache)}, commit avail {Fmt(s.AvailPageFile)}, cache {Fmt(Interlocked.Read(ref liveNativeBytes))}");
        }

        public void CountHit() => Interlocked.Increment(ref hits);
        public void CountMiss() => Interlocked.Increment(ref misses);
        public void CountRedecode() => Interlocked.Increment(ref redecodes);

        long allocFailures, lastAllocWarningTick = -AllocWarningEveryMs;
        const long AllocWarningEveryMs = 5 * 60_000;

        /// <summary>A decoded span went uncached because its native allocation failed (the machine is out of
        /// commit); the caller serves the read from its decode buffer instead of failing it. Warns the user at
        /// most every five minutes: reads still work, but each is decoded again.</summary>
        public void CountAllocationFailure()
        {
            long n = Interlocked.Increment(ref allocFailures);
            long now = Environment.TickCount64, last = Interlocked.Read(ref lastAllocWarningTick);
            if (now - last >= AllocWarningEveryMs && Interlocked.CompareExchange(ref lastAllocWarningTick, now, last) == last)
                Log.Warning($"Out of memory for the decode cache: serving reads without caching them, which is slower ({n:N0} so far). Closing other programs will help.");
        }

        // ---- out of memory in a read -----------------------------------------------------------------

        /// <summary>How many times CachingStream tries a read again after it ran out of memory, before failing it.</summary>
        public const int OutOfMemoryRetries = 7;

        /// <summary>Test seam: the wait after a read's first out-of-memory failure. Each later wait is twice as long:
        /// 100 ms to 6.4 s, 12.7 s in all, well inside the 120 s the Dokan read watchdog allows without decode progress.</summary>
        internal int OutOfMemoryFirstWaitMs = 100;

        long oomRetries, lastOomWarningTick = -AllocWarningEveryMs, lastOomCollectTick = long.MinValue / 2;

        /// <summary>Reads tried again after running out of memory, since the start.</summary>
        public long OutOfMemoryRetryCount => Interlocked.Read(ref oomRetries);

        /// <summary>
        /// A read ran out of memory, and CachingStream will try it again. On 2026-11-29, with the machine's commit
        /// exhausted, the cache was already serving reads uncached (CountAllocationFailure) when ZstdSharp could not
        /// allocate its decoder's window, about 2 MiB, which every read allocates afresh: 2 reads failed. This frees
        /// what the process can - every cache down to its last <see cref="FloorSlots"/> spans and the buffer pool's
        /// idle arrays, then a collection that gives the freed pages back to Windows - and waits, twice as long each
        /// attempt, so that a read when memory runs out is slower rather than failed.
        /// Call with no lock held: this takes registryLock and sleeps.
        /// </summary>
        public void RecoverFromOutOfMemory(int attempt)
        {
            long n = Interlocked.Increment(ref oomRetries);
            int waitMs = OutOfMemoryFirstWaitMs << Math.Clamp(attempt, 0, 16);

            //Best effort, and never throws: the new pool and the log lines need a little memory themselves, and a
            //failure here would end the caller's retries. Shedding comes first because it allocates nothing.
            try
            {
                //below the floor too: a failed read is worse than a cache that refills
                long freed = 0;
                lock (registryLock)
                {
                    while (EvictGlobalOldest(4 * EvictBatchBytes, 0, out long f) && f > 0) freed += f;
                }
                Buffers.BufferPool.ReleaseIdle();

                //at most one collection a second: a dozen readers can run out of memory together
                long now = Environment.TickCount64, lastCollect = Interlocked.Read(ref lastOomCollectTick);
                if (now - lastCollect >= 1000 && Interlocked.CompareExchange(ref lastOomCollectTick, now, lastCollect) == lastCollect)
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
                }

                TelemetryLog.Logger.Information($"MEM out of memory in a read (attempt {attempt + 1} of {OutOfMemoryRetries + 1}): freed {Fmt(freed)} of cache; trying again in {waitMs} ms");
                long lastWarning = Interlocked.Read(ref lastOomWarningTick);
                if (now - lastWarning >= AllocWarningEveryMs && Interlocked.CompareExchange(ref lastOomWarningTick, now, lastWarning) == lastWarning)
                    Log.Warning($"Out of memory while reading: freed {Fmt(freed)} of the decode cache and trying again ({n:N0} so far). Reads are slower until memory is free. Closing other programs will help.");
            }
            catch (OutOfMemoryException)
            {
                //the wait below still gives the machine time
            }

            if (waitMs > 0) Thread.Sleep(waitMs);
        }

        // ---- eviction (under registryLock) -----------------------------------------------------------

        //Evicts from the instance holding the globally-oldest span, leaving the caches at least keepBytes in all.
        bool EvictGlobalOldest(long want, long keepBytes, out long freed)
        {
            freed = 0;
            IGovernedCache? victim = null;
            long oldest = long.MaxValue, cached = 0;
            for (int i = registry.Count - 1; i >= 0; i--)
            {
                if (!registry[i].TryGetTarget(out var c)) { registry.RemoveAt(i); continue; }
                cached += c.CachedBytes;
                if (c.SlotCount <= FloorSlots) continue;
                long t = c.OldestTouchTick;
                if (t <= oldest) { oldest = t; victim = c; }
            }
            if (victim == null || cached <= keepBytes) return false;
            if (victim.TryEvict(Math.Min(want, cached - keepBytes), out freed) && freed > 0)
            {
                Interlocked.Increment(ref evictions);
                Interlocked.Add(ref evictedBytes, freed);
                return true;
            }
            return false;
        }

        // ---- the 1 s tick ----------------------------------------------------------------------------

        long lastShortWarningTick = -ShortWarningEveryMs;   //Tick only (two overlapping ticks could at worst warn twice)
        const long ShortWarningEveryMs = 30 * 60_000;

        internal void Tick()
        {
            RefreshSample();

            if (measured)
            {
                var s = lastSample;
                AdjustFreeFloor(s);
                long headroom = Headroom(s);
                long slack = Math.Min(128L << 20, reserveBytes / 8);
                if (headroom < reserveBytes - slack)
                {
                    long target = reserveBytes - headroom;   // free this much to get back to the reserve
                    var sw = Stopwatch.StartNew();
                    long totalFreed = 0;
                    lock (registryLock)
                    {
                        while (totalFreed < target && EvictGlobalOldest(Math.Min(target - totalFreed, 4 * EvictBatchBytes), floorBytes, out long f) && f > 0)
                            totalFreed += f;
                    }
                    if (totalFreed > 0)
                        TelemetryLog.Logger.Information($"MEM shrink: headroom {Fmt(headroom)} (avail {Fmt(s.AvailPhys)}, file cache {Fmt(s.FileCache)}, commit avail {Fmt(s.AvailPageFile)}) < reserve {Fmt(reserveBytes)}; evicted {Fmt(totalFreed)} in {sw.ElapsedMilliseconds} ms");

                    //held at the floor a gigabyte short: the user is told once in a while, in words (the shrink lines are
                    //telemetry - at the floor they come every second, 1,018 console warnings in one 2026-10-09 run)
                    long now = Environment.TickCount64;
                    if (target - totalFreed > 1L << 30 && now - lastShortWarningTick >= ShortWarningEveryMs)
                    {
                        lastShortWarningTick = now;
                        Log.Warning($"Memory is short: {Fmt(headroom)} available, under the {Fmt(reserveBytes)} kept free for other programs, so the decode cache is held near its {Fmt(floorBytes)} floor and reads are slower. Closing other programs will help.");
                    }
                }
            }

            if (cacheCapBytes != long.MaxValue)
            {
                lock (registryLock)
                {
                    long over = Interlocked.Read(ref liveNativeBytes) - cacheCapBytes;
                    while (over > 0 && EvictGlobalOldest(Math.Min(over, 4 * EvictBatchBytes), 0, out long f) && f > 0) over -= f;
                }
            }

            Report();
        }

        void RefreshSample()
        {
            long live = Interlocked.Read(ref liveNativeBytes);
            var s = sampler(live);
            if (s != null) lastSample = s;
            else if (measured)
            {
                measured = false;
                cacheCapBytes = Math.Min(cacheCapBytes, Math.Max(1L << 30, lastSample.TotalPhys / 4));
                floorBytes = Math.Min(floorBytes, cacheCapBytes / 2);
                Log.Warning($"MEM sampler unavailable; falling back to a fixed cache cap of {Fmt(cacheCapBytes)}");
            }
        }

        void RefreshSampleIfStale()
        {
            if (Environment.TickCount64 - lastSample.Tick > StaleMs) RefreshSample();
        }

        // ---- reporting (state change, or 30 s while active, or 10 min heartbeat) ---------------------

        void Report()
        {
            //the report is telemetry for test runs; a user's exe does not even compose it
            if (!TelemetryLog.Enabled) return;

            var s = lastSample;
            long live = Interlocked.Read(ref liveNativeBytes);
            long over = Interlocked.Read(ref overReserveAdmits);
            long oom = Interlocked.Read(ref oomRetries);

            long cached = 0; int slots = 0; int streams = 0; bool evictable = false;
            lock (registryLock)
            {
                for (int i = registry.Count - 1; i >= 0; i--)
                {
                    if (!registry[i].TryGetTarget(out var c)) { registry.RemoveAt(i); continue; }
                    streams++; cached += c.CachedBytes; slots += c.SlotCount;
                    if (c.SlotCount > FloorSlots) evictable = true;
                }
            }

            long slack = Math.Min(128L << 20, reserveBytes / 8);
            long headroom = Headroom(s);
            //the reserve can shed nothing more (spans being published ride a little over the floor until the next admit)
            bool atFloor = !evictable || cached <= floorBytes + Math.Min(EvictBatchBytes, floorBytes / 8);
            string state = !measured ? "Capped"
                         : atFloor && headroom < reserveBytes ? "Floor"
                         : headroom < reserveBytes - slack ? "Shrinking"
                         : headroom <= reserveBytes + slack ? "AtReserve"
                         : "Growing";

            long now = Environment.TickCount64;
            long m = Interlocked.Read(ref misses), e = Interlocked.Read(ref evictions);
            bool active = m > 0 || e > 0;
            long elapsed = now - lastReportTick;
            bool due = state != lastState || (active && elapsed >= 30_000) || elapsed >= 600_000;
            if (!due) return;

            long h = Interlocked.Exchange(ref hits, 0);
            m = Interlocked.Exchange(ref misses, 0);
            long rd = Interlocked.Exchange(ref redecodes, 0);
            long ev = Interlocked.Exchange(ref evictions, 0);
            long evb = Interlocked.Exchange(ref evictedBytes, 0);
            int gen2now = GC.CollectionCount(2);
            int gen2 = gen2now - lastGen2; lastGen2 = gen2now;
            long inFlight = Math.Max(0, live - cached);
            using var proc = Process.GetCurrentProcess();
            long ws = proc.WorkingSet64, priv = proc.PrivateMemorySize64;

            //telemetry: the test analyses read it from the log file; a user running the exe gets none of it
            TelemetryLog.Logger.Information(
                $"MEM {state}: avail {Fmt(s.AvailPhys)}, file cache {Fmt(s.FileCache)}, commit avail {Fmt(s.AvailPageFile)}, headroom {Fmt(headroom)} (reserve {Fmt(reserveBytes)}{(Volatile.Read(ref freeFloorLowering) != 0 ? $", free floor {Fmt(FreeFloorBytes)}" : "")}) | cache {Fmt(cached)} in {streams} stream(s), {slots} slots | " +
                $"in-flight {Fmt(inFlight)} | pool out {Fmt(Buffers.RentedOutBytes)} | {elapsed / 1000}s: hits {h:N0} misses {m:N0} evicted {ev:N0} ({Fmt(evb)}) " +
                $"redecodes {rd:N0} over-reserve {over:N0}{(oom > 0 ? $" oom-retries {oom:N0}" : "")} gen2 {gen2} | ws {Fmt(ws)} private {Fmt(priv)}");

            lastReportTick = now;
            lastState = state;
        }

        static string Fmt(long b) => b == long.MaxValue ? "none" : Extensions.BytesToString((ulong)Math.Max(0, b));
    }
}
