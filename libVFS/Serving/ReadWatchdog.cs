using libCommon.Streams;
using Serilog;
using System.Collections.Concurrent;

namespace libVFS.Serving
{
    /// <summary>
    /// A read a mount provider is serving, known to <see cref="ReadWatchdog"/> for as long as it runs. A provider whose
    /// reads have a deadline (Dokan abandons an operation that outlives its timeout) derives from this and pushes the
    /// deadline out in <see cref="KeepAlive"/>.
    /// </summary>
    public class WatchedRead(string fileName, long offset, int length)
    {
        public readonly long StartedTick = Environment.TickCount64;

        //identity for the slow-read report: which read is stalling, and where
        public readonly string FileName = fileName;
        public readonly long Offset = offset;
        public readonly int Length = length;

        //`Completed` (guarded by lock(this)) closes a use-after-free: what a provider's KeepAlive touches (Dokan's
        //IDokanFileInfo and its native handle) is valid ONLY while the read is being served. Unregistering the read
        //(ReadWatchdog.Registration.Dispose, which the provider runs before its read returns) sets Completed under the
        //lock; the watchdog takes the same lock and only calls KeepAlive when Completed is false - i.e. while the read
        //is provably still running. Without this, once reads actually run in parallel (many slow reads registered at
        //once), a tick racing a completing read calls DokanResetTimeout on a freed handle and crashes the process
        //with 0xC0000005 (a native access violation that no try/catch can catch).
        internal bool Completed;

        //adaptive-cap bookkeeping (guarded by lock(this)): the DecodeProgress value we last saw, and the tick at which
        //it last advanced. While decode is happening the read is "progressing" and it is kept alive; once
        //LastProgressTick is older than ReadWatchdog's stuck window the mount is stuck.
        internal long ProgressSnapshot;
        internal long LastProgressTick;

        /// <summary>
        /// Called on each tick the read is still running while the mount is still decoding: the provider keeps the read
        /// from being abandoned for another tick. Runs under lock(this), and never after the read was unregistered.
        /// </summary>
        protected internal virtual void KeepAlive()
        {
        }
    }

    /// <summary>
    /// Watches the reads every mount provider is serving: keeps the slow ones alive while the mount makes progress, and
    /// reports stalls while they happen.
    /// <para>
    /// A few reads are genuinely slow - a heavily fragmented file (e.g. a log) scatters its clusters across the
    /// partition, so reading it seeks all over the compressed stream and can take tens of seconds, occasionally minutes.
    /// How long is "too long"? A FIXED elapsed cap is wrong: a 3.4 MB bzip2-scattered log can legitimately need several
    /// minutes of continuous decode, so any cap large enough to let it finish is also large enough to sit uselessly on a
    /// real hang. Instead a read is kept alive for as long as the mount is *making decode progress*
    /// (CachingStream.DecodeProgress, a global counter bumped once per span decoded) and no longer once nothing has been
    /// decoded anywhere for the stuck window - i.e. the pipeline is genuinely stuck, not merely slow. A
    /// pathological-but-progressing file thus runs to completion (gh #87: it used to die at a 10-min cap, and the
    /// external 7z reading the .img - which has no read-retry - hung), while a true deadlock still fails within the
    /// stuck window.
    /// </para>
    /// <para>
    /// A drive-image tree-walk issues millions of tiny fast reads, so there must NOT be a Timer per read (alloc +
    /// schedule + dispose, each taking the global timer-queue lock - measured as the single biggest cost of these
    /// reads). Instead ONE free-running timer watches a registry of in-flight reads: a fast read enters and leaves the
    /// registry between ticks and is never touched, paying only a dictionary insert/remove. The timer only ever touches
    /// reads still running at a tick = the slow ones.
    /// </para>
    /// </summary>
    public static class ReadWatchdog
    {
        /// <summary>How often the in-flight reads are looked at. A provider with a per-operation deadline sets it to
        /// several ticks, so a slow read is kept alive well inside it.</summary>
        public const int TickIntervalMs = 5_000;

        //Give up on a slow read only after this long with the whole mount decoding nothing. Env override
        //(CLONEZILLA_READ_STUCK_SECONDS) for tuning; the default is generous because the cost of over-waiting
        //is just a stuck op held a little longer, while under-waiting reintroduces gh #87.
        static readonly long StuckMs =
            (long.TryParse(Environment.GetEnvironmentVariable("CLONEZILLA_READ_STUCK_SECONDS"), out var stuckSec) && stuckSec > 0
                ? stuckSec : 120) * 1000L;

        static readonly ConcurrentDictionary<long, WatchedRead> InFlightReads = new();
        static long inFlightReadIdSeq;

        //A Timer callback runs on a pool thread, where an unhandled exception terminates the process. The tick
        //only keeps reads alive and reports, so a failure in it (not just in KeepAlive) is logged and
        //retried on the next tick (gh review F22).
        static readonly Timer Watchdog = new(_ =>
        {
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                var now = Environment.TickCount64;
                if (now - lastTickFailureLogTick >= 60_000)
                {
                    lastTickFailureLogTick = now;
                    Log.Warning(ex, "The read watchdog's tick failed; it will run again on the next tick.");
                }
            }
        }, null, TickIntervalMs, TickIntervalMs);

        static long lastTickFailureLogTick = long.MinValue / 2;

        /// <summary>Registers a read for as long as it runs; disposing what this returns unregisters it. The
        /// registration is a struct, so `using var` disposes it with no allocation.</summary>
        public static Registration Watch(WatchedRead read)
        {
            var id = Interlocked.Increment(ref inFlightReadIdSeq);
            read.ProgressSnapshot = Interlocked.Read(ref CachingStream.DecodeProgress);   //baseline: keep alive only on decode AFTER this
            read.LastProgressTick = read.StartedTick;
            InFlightReads[id] = read;
            return new Registration(id);
        }

        public readonly struct Registration(long id) : IDisposable
        {
            public void Dispose()
            {
                if (InFlightReads.TryRemove(id, out var read))
                {
                    //Mark completed under the same lock the timer uses, so a concurrent tick can't call
                    //KeepAlive on this read once it has been served and what it holds is freed.
                    lock (read) { read.Completed = true; }

                    var elapsed = Environment.TickCount64 - read.StartedTick;
                    if (elapsed >= SlowReadThresholdMs) SlowReadReporting.OnSlowReadCompleted(read, elapsed);
                }
            }
        }

        static void Tick()
        {
            if (InFlightReads.IsEmpty)
            {
                SlowReadReporting.OnTick(Environment.TickCount64, 0, 0, null, 0);
                return;
            }
            var now = Environment.TickCount64;
            //Read the global decode counter ONCE per tick (not per read): "is the mount decoding anything?"
            //is a whole-pipeline question, and a single snapshot keeps every in-flight read judged against the
            //same instant.
            var decodeProgress = Interlocked.Read(ref CachingStream.DecodeProgress);
            var inFlight = 0;
            var slow = 0;
            WatchedRead? slowest = null;
            long slowestElapsed = 0;
            foreach (var read in InFlightReads.Values)
            {
                var elapsed = now - read.StartedTick;
                inFlight++;
                if (elapsed >= SlowReadThresholdMs)
                {
                    slow++;
                    if (elapsed > slowestElapsed) { slowestElapsed = elapsed; slowest = read; }
                }
                lock (read)
                {
                    if (read.Completed) continue;   //the read has been served; what it holds may be freed
                    //decode advanced since we last looked -> the mount is making progress; restart this read's
                    //stuck timer. (Any read benefits from any decode: they share the one serving pipeline.)
                    if (decodeProgress != read.ProgressSnapshot)
                    {
                        read.ProgressSnapshot = decodeProgress;
                        read.LastProgressTick = now;
                    }
                    if (now - read.LastProgressTick > StuckMs) continue;   //stuck - stop keeping it alive so it finally fails
                    try { read.KeepAlive(); } catch { }
                }
            }
            SlowReadReporting.OnTick(now, inFlight, slow, slowest, slowestElapsed);
        }

        //--- slow-read reporting -------------------------------------------------------------------
        //The 2026-08-18 bzip2 golden run lost 191 reads to Dokan timeouts (0x800705AA) in five bursts,
        //and 188 of them left NO trace in our log: they were slow, not broken. A read that dies of a
        //timeout throws nothing, so exceptions can never explain a stall. This reports stalls WHILE
        //THEY HAPPEN, off the existing watchdog tick (zero fast-path cost - the tick already walks the
        //in-flight registry): a line whenever the number of slow reads changes (and every 30s while a
        //stall persists) naming the slowest read, plus a line as each slow read completes giving its
        //total duration. How to read the pattern:
        //  many reads slow at once, all long          => the serving pipeline stalled, or the box was starved
        //  one read slow while others flow            => that file is pathological (fragmented / far seeks)
        //  slow reads that log a completion           => the watchdog kept them alive; the client saw a
        //                                                slow read, not an error
        //  a stall with no completions, then timeouts => no decode progress for the stuck window; the mount
        //                                                deadlocked and the watchdog stopped keeping them alive
        const long SlowReadThresholdMs = 5_000;

        static class SlowReadReporting
        {
            static int lastReportedSlow;
            static long lastReportTick;
            const long RepeatIntervalMs = 30_000;   //while a stall persists, re-report at most this often

            public static void OnTick(long now, int inFlight, int slow, WatchedRead? slowest, long slowestElapsed)
            {
                //report on any change in the slow count, and periodically while it stays non-zero
                var changed = slow != lastReportedSlow;
                var due = slow > 0 && now - lastReportTick >= RepeatIntervalMs;
                if (!changed && !due) return;
                lastReportedSlow = slow;
                lastReportTick = now;

                if (slow == 0)
                {
                    Log.Information("SLOWREAD cleared: {InFlight} read(s) in flight, none over {ThresholdSec}s", inFlight, SlowReadThresholdMs / 1000);
                    return;
                }
                Log.Warning("SLOWREAD {Slow} of {InFlight} in-flight read(s) over {ThresholdSec}s; slowest {SlowestSec:N0}s: '{File}' @ {Offset:N0} len {Length:N0}",
                    slow, inFlight, SlowReadThresholdMs / 1000, slowestElapsed / 1000.0,
                    slowest?.FileName, slowest?.Offset ?? 0, slowest?.Length ?? 0);
            }

            //called from Registration.Dispose for reads that ended up slow: how long the read took to complete.
            //This fires when the read RETURNS, so the read did finish. As long as the mount kept decoding, the
            //watchdog kept this read alive the whole time, so a completion here - however long - means the client
            //was served rather than timed out.
            public static void OnSlowReadCompleted(WatchedRead read, long elapsedMs)
            {
                Log.Warning("SLOWREAD done after {Sec:N1}s: '{File}' @ {Offset:N0} len {Length:N0}",
                    elapsedMs / 1000.0, read.FileName, read.Offset, read.Length);
            }
        }
    }
}
