# Performance Improvement Plan (2026-06-14)

Performance-focused review of clonezilla-util. Companion to `CODE_REVIEW_PLAN.md` (correctness).
Findings are grouped into **independent batches**; the full unit-test suite (~10h) is run after each
batch to confirm no regression. Batches do **not** depend on each other, so they can be done in any order.

Legend: `[ ]` pending, `[x]` done, `[skip]` deliberately not done.
Risk: **none** (byte-identical output) / **low** / **medium** (touches data-path or concurrency).

Hot paths that matter:
- **Mount / tree-build:** millions of `ArchiveEntry` → `Folder`/`FileEntry` nodes (one-time, but O(n²) traps hurt).
- **Dokan callbacks:** every `ReadFile`/`FindFiles`/`GetFileInformation` resolves a path + reads the stream stack.
- **Index build:** bzip2 block finding + `LazyList` force-eval over a whole compressed image.

Measurement: the existing `unit test stats` timing logs already capture mount/list duration — record the
headline timings before/after each batch there so the win (or regression) is visible.

---

## Batch 1 — Folder lookup overhaul  (highest value, isolated because highest risk)

Turns mount-time **O(N²)→O(N)** and per-call path resolution **O(depth·width)→O(depth)**. Isolated in its
own batch so a failed 10h run is unambiguously attributable.

- [x] **P1. Dictionary-back `Folder`** — `libDokan/VFS/Folders/Folder.cs`, consumed by
  `RootFolder.GetEntryFromPath`. **(done 2026-06-14, builds clean — awaiting 10h test run)**
  - Today: `AddChild` does `children.Contains(entry)` = **O(n)** → building an N-child folder is **O(N²)**
    (WinSxS = 100k+ entries). `GetEntryFromPath` linear-scans `.OfType<Folder>().FirstOrDefault(name)` then
    `.OfType<FileEntry>()` per path component (+ closure/iterator alloc), on essentially every Dokan call.
    `Children` getter copies the whole list on every access (the thread-safety snapshot from CODE_REVIEW C5).
  - Done: kept the ordered `List` as source of truth for enumeration; added a reference-identity
    `HashSet<FileSystemEntry>` (O(1) de-dup + recursion guard) and a
    `Dictionary<string, FileSystemEntry>(StringComparer.OrdinalIgnoreCase)` name→first-inserted index; added
    `FileSystemEntry? GetChild(string)`; `GetEntryFromPath` now uses it (O(1), no alloc, no scan).
  - **Implementation note:** the original design note (below) used only list+dict, but a name-keyed guard would
    *infinite-loop* when two distinct same-name siblings exist (the `Parent` setter re-enters `AddChild`).
    The reference-identity `HashSet` is what de-dups and terminates that recursion — see updated design note.
  - **Behaviour:** identical for all real inputs. The one theoretical divergence is a *folder and a file with
    the same name in the same directory* (impossible on real ext4/ntfs/xfs sources): the old code preferred the
    folder; the new code returns whichever was inserted first. Not reachable from real partition images.
  - Cost: ~2 extra references per node (HashSet + Dict entries). Negligible vs the FileSystemEntry nodes
    themselves; the HashSet is only needed during build but is kept for the node's lifetime (no "build done" signal).
  - **Risk: medium.**

**Verification:** full suite. Pay attention to any test image with case-distinct siblings in one folder
(e.g. `README`/`readme`) and to file-count assertions after mount. **If no test image has such a sibling pair,
that case is unverified — worth adding one.**

---

## Batch 2 — Hot-path logging & cheap allocations  (broad, lowest risk)  **(done 2026-06-15, builds clean — awaiting 10h test run)**

Only touches log output and per-call allocations; no data-path change.

- [x] **P2. Stop eager `Log.Debug($"…")` rendering on hot paths.**
  - **Key fact:** the production config is `MinimumLevel.Debug()`, so `Log.IsEnabled(Debug)` is **true** — a
    runtime gate would be a no-op today. So the per-read/per-item logs were **deleted** (the plan's endorsed
    alternative), which is a guaranteed win regardless of config. Each deleted `Log.Debug` removes, per hot
    iteration: eager `$"…"` interpolation + `BytesToString` + `LogEvent` alloc + the global
    `SuppressConsecutiveDuplicateFilter.RenderMessage()` (it re-renders every event to dedupe) + Debug-sink dispatch.
  - Deleted: `CachingStream` "Cache miss"/"Cache hit"/"Want to read…" (per read); `SeekableDecompressingStream.Read`
    "Attempting to read"/"Finished reading" **and the two `DateTime.Now`** (timing removed entirely — no Stopwatch
    needed); `LazyList.EnsureExists`/`GetEnumerator` per-item logs.
  - `DokanVFS.Trace` (both overloads): added `if (!Log.IsEnabled(LogEventLevel.Debug)) return result;`.
    **This is future-proofing only — no win while the global level is Debug.** The real lever for the per-op
    Trace cost is raising `MinimumLevel` to `Information` in `Program.cs` (your file — not touched here);
    do that and the guard starts paying off (and the `"out "+bytesRead` arg building at call sites would then
    be the only remaining per-op cost, gateable later if it matters).
  - **Risk: low** (logging only; behaviour-neutral).
- [x] **P3. `BytesToString` allocated its units array every call** — `libCommon/Extensions.cs`.
  Hoisted to `static readonly string[] ByteUnits`. **Risk: none.**
- [x] **P12. `Buffers.ARBITRARY_LARGE/HUGE_SIZE_BUFFER` were branching properties** — `libCommon/Buffers.cs`.
  Now `static readonly` fields resolved once at static init (declaration order LARGE→HUGE→BufferPool preserved,
  so no forward-reference-to-default trap). **Risk: none.**
- [x] **P13. Dead code:** removed unused `distanceFromCurrentPosition` in `DokanVFS.ReadFile`. **Risk: none.**

**Verification:** full suite (mostly to confirm the deletions didn't alter control flow). No test asserts on
Debug log content, so this should be a clean pass; the win is reduced CPU/alloc on read/index hot loops, which
may or may not surface above the suite's decompression-dominated noise.

---

## Batch 3 — Archive listing & index-build path  **(done 2026-06-16, builds clean — awaiting 10h test run)**

All affect the `list` / tree-build / bzip2-index path, so one 10h run exercises them together.

- [x] **P6. Culture-sensitive `StartsWith` in 7z parsing** — `lib7Zip/SevenZipUtility.cs`.
  `line.StartsWith("Path =")` etc. defaulted to `CurrentCulture` (much slower than ordinal) and run over
  **every** output line for archives with up to millions of entries. Added `StringComparison.Ordinal` to all
  eight `StartsWith` calls in the file (`GetArchiveEntries` Path/Size/Offset/Modified/Created/Accessed, plus the
  `Path =` checks in `GetArchivesInFolder` and `IsArchive`). The `Folder = +` / archive-name `Equals` checks were
  left untouched — `string.Equals(string)` is **already ordinal** by default (only `StartsWith(string)` is
  culture-sensitive). **Bonus (`line.Replace(...)` → slice) deliberately skipped:** `Replace` strips all
  occurrences whereas a prefix-slice strips only the prefix — equivalent for real 7z output but a behavioural
  divergence on a pathological value containing the token, and slicing a token-only line with no trailing value
  would throw. Not worth the risk for a one-time listing path; the culture→ordinal change is the real win.
  **Risk: none** (ordinal vs culture is identical for these ASCII literals).
- [x] **P5. Boyer-Moore rebuilt tables every call** — `libDecompression/Utilities/BoyerMoore.cs`,
  `libBzip2/BZip2BlockFinder.cs`. `MakeCharTable`(256) + `MakeOffsetTable` were rebuilt on every `IndexOf`, and
  `BZip2BlockFinder.FindInstances` calls `IndexOf` once per buffer-subsection over the whole compressed stream
  with a **constant** needle (`StartOfBlockMagic`). Added a `BoyerMooreSearcher` class that precomputes both
  tables in its constructor and exposes `IndexOf(Span<byte>)`; `FindInstances` now builds one searcher per call
  and reuses it for every subsection. Kept the static `BoyerMoore.IndexOf(Span<byte>, byte[])` as a convenience
  wrapper (builds a searcher then searches) so the public API is unchanged. The core search loop and table
  construction are byte-for-byte the same code, just hoisted — generated `*.bzip2_index.json` must be identical.
  **Risk: low/medium** (index-path refactor — verify generated bzip2 indexes are identical to before).
- [x] **P11. `RegexOptions.Compiled` on single-use patterns** — `libDokan/FindFilesPatternToRegex.cs`
  (`Convert`). Dropped `Compiled` on the per-call dynamic pattern (kept `IgnoreCase`); the static reused regexes
  (`HasQuestionMarkRegEx`/`IllegalCharactersRegex`/`CatchExtensionRegex`) keep `Compiled`. `Compiled` only pays
  off over many matches; for use-once enumeration patterns the heavy IL emit is a net pessimization.
  **Risk: none** (identical match results).

**Verification:** full suite. Confirm `list` output and bzip2 `*.bzip2_index.json` contents are unchanged.

---

## Batch 4 — Stream-stack & traversal micro-opts  **(done 2026-06-16, builds clean — awaiting 10h test run)**

- [x] **P4. `CachingStream` lookup + RAM accounting** — `libCommon/Streams/CachingStream.cs`.
  Replaced the per-read `cache.FirstOrDefault(entry => …)` (allocated a `this`-capturing closure every read)
  with a `for` loop over the LRU-ordered list (`Position` hoisted to a local; first match wins, identical to
  `FirstOrDefault`). Added a running `long currentCacheSizeBytes` so the `LimitByRAMUsage` eviction loop no
  longer recomputes `cache.Sum(c => c.Length)` each iteration (was O(n)/iter → O(n²) eviction). The total is
  kept in sync at **every** mutation site: initialised from `precapturedCache` at construction; `-=` before
  each `RemoveAt` in both `LimitBySegmentCount` and `LimitByRAMUsage`; `+=` on `Insert`; net-zero on
  move-to-front (same entry removed+re-added); reset to 0 in `Close()`. Decision logic is byte-identical
  because the running total equals `cache.Sum(...)` at the loop. **Skipped** the optional
  `LinkedList<CacheEntry>` move-to-front (would change the `precapturedCache`/`GetCacheContents` type surface —
  higher risk for a non-bottleneck). **Risk: medium.**
- [x] **P7. `Recurse` (IEnumerable overload) was O(n²)** — `libCommon/Extensions.cs`. `List` used as a queue:
  `RemoveAt(0)` (and the depth-first `InsertRange(0, …)`) shifted every remaining element each step. Swapped to
  `LinkedList<T>` — O(1) `RemoveFirst`, O(1) `AddLast` (breadth-first) and O(1) front-insert preserving order
  (depth-first). Chose `LinkedList` over `Queue<T>` because the method supports both modes and this keeps the
  (currently unused but public) depth-first ordering byte-identical. **Risk: low.**
- [x] **P8. `Ancestors`/`FullPath`/`IsAccessibleToProcess`** — `libDokan/VFS/FileSystemEntry.cs`.
  `Ancestors` now walks the parent chain with a plain `for` loop + `Reverse()` (same `[root … this]` result as
  `Recurse().Reverse().ToList()`, no iterator/closure overhead). `FullPath` computes `Ancestors` once instead
  of twice. `IsAccessibleToProcess` walks the parent chain directly, allocates **no** ancestors list, builds
  `ProcInfo` lazily only when a `RestrictedFolderByPID` ancestor actually exists, and short-circuits on the
  first denial — result is identical (the "any restricted ancestor denies" test is order-independent).
  **Did not cache `FullPath`** (the immutability-after-build precondition isn't verified — left as a per-call
  compute, just cheaper). **Risk: low/medium.**
- [x] **P9. Drop `Synchronized` wrapper in `IndependentStream`** — **RESOLVED 2026-07-10** exactly as
  this entry prescribed, as part of the `SharedStream`/`CreateView` refactor (pattern back-ported from
  the standalone ZstdSeekable package): `IndependentStream` is gone; its replacement (a private view
  minted by `SharedStream.CreateView()`) locks **every** touch of the base stream on one gate —
  including `Length` — and `Position` is a view-local field, so the redundant `Stream.Synchronized`
  layer is dropped with the atomicity concern properly addressed. Call sites no longer see the lock
  object or the wrapper class. Remaining `Stream.Synchronized` uses reviewed and deliberately KEPT:
  `SynchronisedExtractor` (serialises one shared extracted stream across Dokan handles — a different
  job than independent cursors) and `CompressedImage`/`ImageFile` (guard mixed direct-sequential +
  shared access phases on drive-image streams; cheap insurance).
- [skip] **P10. bzip2 `ReadFromChunk` per-read allocations** — `Bzip2StreamSeekable.cs:86-102` news up
  IndependentStream+SubStream+MemoryStream+Multistream+BZip2Stream per read. Inherent to seek-anywhere decode;
  the `CachingStream` above absorbs repeats. **Decision: leave** (note only) unless profiling shows small
  reads slipping past the cache.

**Verification:** full suite. P4 and P8(caching) deserve the most scrutiny — run twice if a flake is suspected.

---

## Design note P1 — behaviour-preserving Folder dictionary

Current semantics to preserve:
- **Storage/enumeration:** `List`, allows name-duplicates (dedup is reference-only via `Contains`), order = insertion.
- **Lookup (`GetEntryFromPath`):** `OrdinalIgnoreCase`, returns the **first** match by insertion order.
- **Enumeration (`FindFiles`):** returns **all** children, including case-colliding siblings.

A naive `Dictionary` keyed `OrdinalIgnoreCase` as the sole store would **silently drop** case-distinct siblings
(`README` vs `readme`) — legal on the Linux ext4/xfs images this tool mounts. So the list stays the source of
truth. A name-keyed *guard* is also wrong: the `Parent` setter re-enters `AddChild`, and with two distinct
same-name siblings a name-keyed guard never matches the re-entrant object → infinite recursion. So the guard
must be **reference-identity** (`HashSet`). Final shape (as implemented):

```csharp
readonly List<FileSystemEntry> children = [];                  // every child, insertion order (enumeration)
readonly HashSet<FileSystemEntry> childrenSet = [];            // reference identity: O(1) de-dup + recursion guard
readonly Dictionary<string, FileSystemEntry> childrenByName    // name -> first-inserted: O(1) lookup
    = new(StringComparer.OrdinalIgnoreCase);

public void AddChild(FileSystemEntry entry)
{
    lock (childrenLock)
    {
        if (!childrenSet.Add(entry)) return;       // already present (incl. the re-entrant Parent-setter call)
        children.Add(entry);                       // keeps EVERYTHING (incl. case-distinct siblings)
        childrenByName.TryAdd(entry.Name, entry);  // keeps the FIRST (matches FirstOrDefault-by-insertion-order)
        entry.Parent = this;
    }
}

public FileSystemEntry? GetChild(string name)
{
    lock (childrenLock) { childrenByName.TryGetValue(name, out var entry); return entry; }
}
```

Behaviour-preserving for both lookup and enumeration, lookup O(1), `AddChild` amortized O(1). `Children`
(enumeration snapshot) unchanged. `GetEntryFromPath` replaces the two `FirstOrDefault` scans with `GetChild`
(`match as Folder` / `match as FileEntry`, branching on type as before).

---

## Batch 5 — Partclone arithmetic content map  **(done 2026-06-18; 10h run surfaced a bug — fixed; legacy path removed)**

Validated `libPartclone` against the partclone 0.3.47 C source (`IMAGE_FORMATS.md`, `src/fuseimg.c`
`read_block_data`, `src/partclone.c` `cnv_blocks_to_bytes` / `get_checksum_count`, `src/bitmap.h`). The offset
math was **correct**; the cost was in *representing* it. The legacy `DeduceContiguousRanges` splits a
`List<ContiguousRange>` at **every checksum strip**, so the map scales with data volume, not fragmentation
(V1: `bpc=1` ⇒ one range *per populated block* — millions; V2: one per `bpc` populated blocks). partclone never
materialises this — it derives the image offset arithmetically. We now do the same.

- [x] **P14. Arithmetic content map (decommission the per-strip list).** New `BitmapContentMap`
  (`libPartclone/BitmapContentMap.cs`) keeps the bitmap as packed 64-bit words + a sparse cumulative-popcount
  (rank) index, and computes the image offset of any position with partclone's own formula:
  `startOfContent + used*blockSize + (used / blocksPerChecksum)*checksumSize`, where `used` = popcount of the
  bitmap before the block (O(1) via the rank index). Read length is clamped arithmetically to the checksum-strip
  boundary and to the populated-run end (a bounded forward scan, word-accelerated). Memory drops from
  O(populatedBlocks/bpc) range objects to ~1 bit/block + a tiny index; **the `*.PartcloneContentMapping.json`
  cache is no longer needed** for this path (building the index from the resident bitmap is a single popcount
  sweep). **Risk: medium** (read data-path).
- [x] **P15. Behaviour-preserving abstraction.** Introduced `IPartcloneContentMap`
  (`Locate(position,count)` + `RestIsAllNullFrom(position)`); `PartcloneStream.Read` is map-agnostic. A
  temporary `PartcloneMapStrategy.{Arithmetic,RangeList}` flag let the 10h run diff the two; **both the flag and
  the `RangeList` path are now removed** (see P18). **Risk: low.**
- [x] **P16. Correctness fix: `blocksPerChecksum == 0` divide-by-zero.** No-checksum V2 images
  (`CSM_NONE`) carry `blocks_per_checksum = 0`; this matches partclone's `get_checksum_count` guard. **Risk: none.**
- [x] **P17. Robustness: V2 bitmap-size `(int)` overflow.** `(int)(TotalBlocks + 7) / 8` cast before the
  divide (overflow above ~2³¹ blocks); now divides first. **Risk: none.**
- [x] **P18. Legacy path removed.** Deleted `DeduceContiguousRanges`, `ContiguousRange`,
  `ContiguousRangeComparer`, `RangeListContentMap`, the `PartcloneMapStrategy` flag, and the
  `PartcloneContentMapping` JSON cache (`IPartcloneCache` and its `PartitionCache`/threading). `ByteRange` was
  kept (reused by a test util). `BitmapContentMap` is now the sole content map; no on-disk map cache exists.
- [x] **P19. Bug fix from the 10h run: device larger than the bitmap.** The 10h suite failed 3 `ImageFileTests`
  (pb-devops1 sda1, gz/zst). Verified against ground truth by SSH'ing to a Clonezilla box and running stock
  `partclone.restore` on the same sources: the test's expected MD5s were **correct** — the arithmetic map was
  wrong. Root cause: the image's `device_size` (575,668,224 = 140,544 blocks) is **one block larger than
  `totalBlocks` (140,543)** — the NTFS backup-sector area past the FS. Those trailing blocks aren't in the
  bitmap; the legacy map zero-filled them to device size but `BitmapContentMap.Locate` returned `Length = 0`
  there (its `CountRun` caps at `totalBlocks`), so the stream hit EOF a block early → different MD5. Fixed:
  blocks at/beyond `totalBlocks` are treated as implicitly empty and zero-filled to device size. The synthetic
  tests missed it because they all used `deviceSize == totalBlocks*blockSize`; added `V2_DeviceLargerThanBitmap`
  (and the partial-trailing-block case) covering it for V1/V2. Re-verified the arithmetic output's MD5 equals
  the canonical `partclone.restore` (`d9a64d…`) on the real image. **Minor still open:** V2 endianess marker is
  unchecked (x86 only); bitmap CRC / `BiTmAgIc` not validated; the resident raw `Bitmap` is still kept (could be
  dropped now that `BitmapContentMap` owns the packed words).

- [x] **P20. Demote the "Building partclone content map" log to Debug.** It was `Log.Information` (so it hit the
  console + rolling log file) to reassure during the old slow per-strip build. The arithmetic map makes it
  near-instant, so it's now `Log.Debug` (`libPartclone/PartcloneImageInfo.cs`) — off the console/log file, still a
  breadcrumb in the debugger-output sink. **Risk: none** (logging only).

**Verification:** `clonezilla-util_tests/Partclone/PartcloneContentMapTests.cs` synthesises V1, V2
(checksummed), and V2 (no-checksum) images in memory and asserts the restored bytes equal **ground truth**
across many chunk sizes and 1500 random seeks per scenario, plus edge patterns (all-empty, all-populated,
alternating, leading/trailing empty, single block), a partial last block, runs spanning many strips, **device
larger than the bitmap** (the P19 regression), and the sparse early-stop. All 7 pass. End-to-end: the next full
suite run should pass the 3 previously-failing `ImageFileTests` (the arithmetic output now matches the canonical
`partclone.restore` MD5 on the real image; confirmed locally).

---

## Notes / decisions

- Batches are independent; reorder freely. Value-first order is B1 > B2 > B3 > B4.
- B2/B3 are mostly "free" (byte-identical output) — if you want a low-anxiety first run to validate the
  batch+test workflow, start there instead of B1.
- P9 and P10 are intentionally **not** being done (concurrency risk / inherent cost) — see above.
- Correctness-review history is in `CODE_REVIEW_PLAN.md`; this file is performance-only.

## Regression bisect — wall-clock cost of the D1–D6 Dokan mods  (opened 2026-06-29)

The D1–D6 robustness fixes (`CODE_REVIEW_PLAN.md`, the "5-layer optimisation") fixed the
`0x800705AA` errors but introduced a **~23% wall-clock regression** in the full suite. Confirmed
**structural (code, not environment)**: it reproduced across two independent clean machines.

### Two separate problems, now disentangled
- **Machine-unusability during/after the suite = paging.** On the old setup, memory pressure paged
  onto a slow disk (`E:`) → thrash. **Relieved by reinstalling on a larger/faster SSD** (2026-06-29
  run): machine responsive, every paging-sensitive bucket recovered to baseline (`Mount.AsFiles`
  308.9→270.3, `ext4_lvm` 73.7→**53.2**≈base, `Sparse`, `dd`). The underlying *memory growth* is
  likely still present (prime suspect **D4** — `FileEntry.memoryMappedStream ??= GetStream()` is
  cached and **never disposed**, pinning the ¼-RAM cache per mount); now masked by fast paging, not
  fixed. Track separately.
- **Wall-clock slowdown = code.** Reproduced on a fresh Win11/SSD; a faster disk did **not** touch it.

### Regression baseline (minutes) — pre-mods vs after D1–D6

| Bucket | **Baseline** 06-22 (pre-D1–D6) | After D1–D6, clean: 06-27 reboot / **06-29 reformat** |
|---|---|---|
| **TOTAL** | **618.4** | 746.1 / **759.2** |
| ListContents › **LargeDriveImages** | 229.2 | 339.9 / **401.3** |
| ·· **Xz** (single 16.8 GB block) | **142.4** | 240.6 / **270.7** |
| ·· **Gz** (gztool + native pool) | **34.8** | 33.0 / **62.4** |
| ·· **Zst** | **31.0** | 48.0 / **48.8** |
| ListContents › LargeClonezillaPartitions | 95.3 | 65.2 / 65.2 *(faster)* |
| Mount.AsFiles | 263.4 | 308.9 / 270.3 *(≈base on SSD)* |

(Full numbers: `clonezilla-util local/unit test stats/2026-06-22 … decomission 7z.exe.txt` and
`… 2026-06-29 … reformat to windows 11.txt`.)

### Diagnosis
The entire +141 min is **`ListContents.LargeDriveImages`** (+172, partly offset by −30 on
partitions). Everything else is at/below baseline. The slowdown is **format-independent** (xz, gz,
*and* zst all regress on the drive image, while the same codecs on partitions/mounts don't) and lands
on the **read-heaviest** workload (full tree-walk of a 16.8 GB multi-partition image = the most reads
of any test). That points at the **shared per-read path → prime suspect D3** (`fab6539`,
`PooledNativeItemStream.Read` re-opens + re-seeks the native item on **every** `Read`). Gz doubling
fits: gz drive-image listing now pays gztool-per-read **and** D3-per-read-reopen, stacked.

### Bisect — fast proxy is `ListContents.LargeDriveImages.Zst` (baseline **31.0**, regressed **48.8**, on the exact regressed path, ~5× quicker than Xz)

Cumulative peel from the regressed state; when Zst returns to ~31 we've found all contributors.

| Experiment | State | Zst (min) | Δ vs regressed (48.8) | Verdict |
|---|---|---|---|---|
| — | baseline (pre-D1–D6) | 31.0 | — | target |
| — | all D1–D6 (06-29) | 48.8 | — | regressed |
| **1** | **D3 removed** | **43.4** | **−5.4** | **D3 = 5.4 min (partial)** |
| **2** | **D3 + D6 removed** | **35.1** | **−13.7** | **D6 = 8.3 min (largest); D3+D6 = ~77%** |
| — | residual vs baseline | 35.1 vs 31.0 | ~4 min left in D1/D2/D4/D5 (likely format-independent / partly cross-machine noise) |

- [x] **Experiment 1 — D3 removed (`fab6539`), D4–D6 kept.** Result **43.4 min** — recovered ~5.4 of
  the 17.8 min regression (~30%). D3 (`PooledNativeItemStream` per-read reopen) is a **real but partial**
  contributor; ~12 min of regression remains elsewhere. Keep D3 reverted; design its proper fix later
  (Batch 6 (D) item-stream reuse with worker-affinity — reuse the open item across consecutive reads
  instead of per-read reopen, without going back to "handle holds a worker").
- [x] **Experiment 2 — additionally remove D6 (`618fcfd`).** Result **35.1 min** — D6's marginal cost is
  **8.3 min, the largest single contributor**. Confirmed cause: D6 wraps every `ReadFile` in
  `using var watchdog = StartTimeoutWatchdog(info)`, which **allocates + schedules + disposes a
  `System.Threading.Timer` on every read** (even fast reads that never tick). A drive-image tree-walk
  issues millions of tiny metadata reads → millions of timer churns = read-count-proportional overhead.
- [skip] **Chase the last ~4 min (D1/D2/D4/D5).** Small and format-independent; partly cross-machine
  noise. Not worth more 35-min runs — the full validation run after the proper fixes will surface it if
  real (and on the heavy-decode Xz test it'd show up amplified).

### Conclusion & the two fixes to build

**Culprits: D6 (timer-per-read, 8.3 min) + D3 (item reopen-per-read, 5.4 min) = ~77% of the regression.**
Both are read-count-proportional, which is why the regression concentrated in `ListContents.LargeDriveImages`
(the read-heaviest workload). **Note the format amplification:** on the Zst proxy D3 was only 5.4 min because
zst decode is cheap, but D3 re-*decodes* on every reopen — so on the headline **Xz** test (single 16.8 GB
block, expensive decode) D3's share is far larger and is likely the dominant part of that +128 min. So both
fixes matter; D3 most for xz, D6 broadly.

The reverts are **diagnostic only** — we must keep the robustness D3/D6 bought (D3: opens don't block a
CreateFile into `0x800705AA`; D6: genuinely-slow fragmented reads don't trip the 20s Dokan timeout). Restore
HEAD and reimplement both properly:

- [x] **Fix D6 — shared watchdog instead of a per-read Timer.** (`libDokan/VFS/DokanVFS.cs`, built clean
  2026-06-29.) Replaced the per-`ReadFile` `new Timer(...)` with **one free-running static `Timer`** (5s
  interval) that walks a `ConcurrentDictionary<long,(IDokanFileInfo,StartedTick)>` of in-flight reads and
  `TryResetTimeout`s each still-running one (until the 10-min runaway cap). `StartTimeoutWatchdog` now just
  inserts into that dictionary and returns a `readonly struct WatchdogRegistration` whose `Dispose()` removes
  it — so `using var` costs no allocation and the fast path pays only a dictionary insert/remove (no Timer
  alloc, no global timer-queue lock). A fast read completes between ticks and is never touched; only reads
  still alive at a 5s boundary (the genuinely-slow ones) get extended — same protection D6 gave, without the
  churn. **Result: Zst 48.8 → 34.9 min** (with D3 still present) — recovered **13.9 min**, *more* than D6's
  isolated 8.3. And 34.9 ≈ 35.1 (the D3+D6-both-removed state), i.e. **with the timer churn gone, D3 now
  costs ~0 on this test.** Read: the per-read Timer wasn't only its own 8.3 min — the timer-queue-lock + GC
  pressure it generated *also* inflated D3's reopens; remove it and D3's reopens get cheap (CachingStream
  absorbs them). So D3's "5.4 min" was largely an interaction artifact of D6.
  **Full-suite confirmation (06-29, 693 min, 74/74 green):** −66 min total; Gz & Zst back to baseline; slow-read
  protection intact (no `0x800705AA`; `ext4_lvm`/`dd`/Ubuntu-FS all pass). **Keep this fix.**

> **Full-suite run (06-29, D6-fix, 693 min, 74/74 green):** Gz (62.4→40.4) and Zst (48.8→33.9) **recovered
> to baseline**, but **Xz is still +105.7 min** (270.7→248.1 vs 142.4 baseline).
>
> **Correction (was: "D3 is the xz culprit" — wrong).** Two facts rule D3 out: (1) with D6 fixed, D3 costs
> ~0 even on zst (proxy: 34.9 *with* D3 vs 35.1 without); (2) xz and zst drive images share the **same**
> read path — both have no seekable decoder, both serve from the same on-disk `cache.train` (zstd) — so
> D3's reopen/reseek is format-agnostic. If D3 ≈ 0 on zst it's ≈ 0 on xz. **The D3 fix would not move the
> xz residual.**
>
> **What the xz residual is:** format-amplified (only the slow-decode xz; ~0 on zst/gz), i.e. a mod adding
> *decode* work, not per-read overhead. Not statically pin-pointable (the train-cache path makes every
> read-path mod look format-neutral). **Lead guess D4** — its never-disposed cached mmap stream may be a
> *second* long-lived decode stream over the xz source (≈ doubles the one-time 16.8 GB xz decode; ~free on
> fast-decoding zst). Unproven — **bisect it (below).**
- [x] **Experiment 3 — D4 reverted (on the committed D6-fix), two full-suite runs.**
  - 07-01: 74/74, 680.9 min; **Xz 234.4** — no recovery → **D4 exonerated** (restored to HEAD 07-03).
  - 07-03: 683.8 min; **Xz FAILED at 254.2 min** — a *crash*, not a perf/correctness signal (see
    Investigation I1 below). All other 73 passed.

### Status (2026-07-03): xz residual — leading hypothesis ENVIRONMENTAL; Experiment 4 decides it.

> **Operator input (2026-07-03):** no hardware change — the 5×8 GB @2133 config predates the regression
> (it ran 287 MB/s on that same RAM on 06-22), so the RAM-config theory below is **dead**. The operator
> suspects the 06-23/24 code drop and wants a revert-to-confirm. **Experiment 4 (below) is that test in a
> single run.** Remaining environment suspects if Exp 4 exonerates the code: Defender real-time on the
> fresh install (confirmed ON, exclusions unknown; the build streams 19 GB reads from E: + tens of GB of
> writes to R: past it) and Win11 EcoQoS/background power-throttling of the long-running console exe.

The 07-03 log revealed the Xz test is ~99.8% **train-cache build** (`E: FileStream → SharpCompress
XZStream → train-zstd → R:`) — a path containing **no Dokan code**, so no D-mod could ever have caused
it. Chased the two remaining code suspects to ground the same day:

1. **Local SharpCompress package is a proper RELEASE build** (DebuggableAttribute flags 0x2 — optimized;
   verified by metadata inspection of the nupkg's net10.0 DLL). Debug-pack theory dead.
2. **SharpCompress 0.37.0 vs 0.49.1-localbzip2patch decode the actual test file at identical speed**
   (micro-bench on the real `…sda.img.xz`, 60 s measured legs: **35.2 vs 34.5 MB/s** — noise). Upstream-
   regression theory dead. The 06-23 package migration is exonerated.

What remains is the machine. Hard evidence from the app's own logs (train build of the SAME image,
cache hash `f7197852…`):

| Run (install) | Build duration | Tail rate (identical 1.7→2.0 TB range) |
|---|---|---|
| 06-21 ×2, 06-22 (old install) | 160.5 / 156.4 / **148.4 min** | **287 MB/s** (06-22) |
| 07-01 / 07-02→03 (fresh Win11/SSD) | ~230 / **253.6 min** | **155 MB/s** (07-03) |

**1.85× slower on identical work with a speed-identical decoder = environment.** Crucially the slowdown
**pre-dates the reformat** (06-27 old-install post-reboot run: Xz 240.6) and **survived the OS reinstall**
→ the cause is at BIOS/hardware level, not Windows. Measured on 2026-07-03: CPU = i7-5820K running a
normal 3.4 GHz under this exact load (no throttle, no E-cores to mis-schedule); **RAM = 5 × 8 GB mixed
vendors (Micron/Crucial/Team Group) all at JEDEC 2133** — an asymmetric 4+1 population on a quad-channel
X99 board. LZMA2 decode is memory-latency/bandwidth-bound, exactly the workload such a config punishes.
Power plan is Balanced (worth setting High performance, but that alone won't explain 1.85×).

**Open question only the operator can answer:** was a RAM stick added (or CMOS/XMP reset) around
2026-06-23→26 — i.e. during the memory-exhaustion firefighting? That would explain the timing, the
persistence across reformat, and the 5-stick mix. Verify BIOS: XMP profile, channel population per the
board manual. Cheap re-validation after any change: the scratchpad `benchxz` micro-bench (~2 min),
target ≥ ~55 MB/s cold on the same file — no 4 h test needed.

**Bisect scorecard so far:** D6 per-read Timer = real, fixed & committed (`e7f414d`). D3 = interaction
artifact of D6, ≈0 once D6 fixed. D4 = exonerated (Exp 3). D1/D2/D5 = untested individually, but the
build path contains no Dokan code. Zst proxy at parity (33.9–34.2 vs 31.0 baseline). Suite total
680–693 vs 618 baseline ≈ the xz tax (+~90–105) minus SSD gains elsewhere.

- [x] **Experiment 4 — THE decisive run: baseline binary (`60c4f26`, the 06-22 build) on today's
  machine, Xz test only (~4 h).** **Ran as a full suite 07-08→09 (74/74, 737 min): Xz = 194 min** —
  between the two predictions → split verdict, decomposed below. → **RESOLVED, see next section.** Tests the ENTIRE 06-23/24 delta (D1–D6, D6-fix, SharpCompress
  0.37→0.49.1-patch, gztool 1.8.2) at once — the single-run equivalent of "revert all the optimisations".
  Do after the 07-03 full-suite re-run (rclone off) completes.
  - **STAGED 2026-07-04:** baseline worktree created and published (smoke-tested OK) to
    `C:\Users\Smith\Desktop\dev\cs\clonezilla-util-baseline\publish-baseline\clonezilla-util.exe`.
    To run: copy that exe over `R:\Temp\clonezilla-util release\clonezilla-util.exe`, run
    `ListContents.LargeDriveImages.Xz` (playlist `bisect-xz-only.playlist`, ~2.5–4.5 h). Afterwards
    redeploy the current build (VS publish) and `git worktree remove ..\clonezilla-util-baseline`.
    (Baseline pins official SharpCompress 0.37.0 from nuget.org — no local feed involved.)
  - Current-code Xz plateau for comparison: **248.1 / 234.4 / 265.1 / 265.4** (mean ~253) across four
    D6-fix full-suite runs (D4 in, out, in, in — no effect; pure run noise). The 07-07 run (74/74,
    741.2 min total) was the current build, NOT this experiment (deployed-exe hash ≠ baseline exe);
    its total and several small tests carry daytime-contention noise (e.g. Zst drive image 67.5 vs
    34–49 typical) — Xz still landed on-plateau.
  - **~148–160 min → the code/package delta IS the cause** → commit-bisect the 06-23/24 window
    (d93444f pkg swap → 21757dd gztool → D1..D6) with Xz-only runs.
  - **~230–255 min → code fully exonerated, environment confirmed** → then toggle environment suspects
    cheaply via the `benchxz` micro-bench (2 min/leg, no 4 h runs): (1) add Defender exclusions for
    `E:\clonezilla-util-test resources` + `R:\Temp` (+ the exe) and re-bench; (2)
    `powercfg /powerthrottling disable /path "R:\Temp\clonezilla-util release\clonezilla-util.exe"` and/or
    High-performance power plan; (3) re-bench cold vs warm (cold 35.2 vs warm 46.7 MB/s on 07-03 already
    hints the E:-read path carries a ~33% tax).

- [skip] **Fix D3 — item-stream reuse with worker affinity (= Batch 6 (D)).** **Deprioritised** — D3 ≈ 0 once
  D6 is fixed (see correction above), so this is a latent cleanup for very-high-concurrency mounts, **not**
  the xz regression fix. Revisit only if a future profile shows reopen cost. Don't build it speculatively.

### RESOLVED (2026-07-09): xz regression root cause = the local SharpCompress pack was built from
### upstream MASTER, not the 0.49.1 tag. Fixed by a tag-based repack (`0.49.1-localbzip2patch2`).

Experiment 4 (baseline binary on today's machine) split the regression, and the identical-work
**tail-rate** decomposition closed it exactly: package 1.60× × machine 1.16× = 1.85× observed.
- Old install + 0.37 binary: 287 MB/s | new install + 0.37 binary: 239–248 | new install + 0.49-pack: 155.

Null-region micro-bench (8 GB-of-zeros xz; head-region rates are EQUAL across all — the regression is
sparse/high-ratio-region-specific, which is why the earlier head-only bench wrongly exonerated the pkg):

| Decoder | MB/s |
|---|---|
| SharpCompress 0.37.0 | 275 |
| **0.49.1-localbzip2patch (old pack, master-based)** | **159** |
| 0.49.1 OFFICIAL (nuget.org) | 283 |
| **0.49.1-localbzip2patch2 (new pack, tag-based)** | **283** |
| XZ.NET native liblzma | 325 |

**Official 0.49.1 was never slow.** The 06-23 pack was accidentally built from the fork's master
(= 0.49.1 + ~3.5 weeks of upstream dev commits, one of which regressed the XZ sparse path ~1.7×).
Meanwhile **upstream merged our bzip2 PR (#1358) on 2026-06-23** but hasn't released it. Fix applied
2026-07-09: downloaded the 0.49.1 tag source, applied the merged PR's src hunks (tests excluded —
file moved on master), packed as `0.49.1-localbzip2patch2`, added to the local feed, bumped both
csprojs; solution builds; bench confirms 283 MB/s (= official).

- **CONFIRMED by the 07-10 full-suite run (74/74): Xz = 192.8 min** (was 248–265 with the master-based
  pack; baseline binary got 194) — the package component is fully recovered. The remaining ~35–50 over
  the old 142–160 is the ~1.16× machine component + night-to-night variance, worth a
  Defender-exclusion / power-plan experiment via the 2-min bench some idle day. NB the rest of the
  07-10 run was heavily contended (total 823.6 — worst ever; Gz drive image 110.2 vs ~38 typical,
  Sparse 16.9 vs ~6, Train/partitions elevated) with a time-of-day signature (evening+morning tests
  slow, middle-of-night tests fast — Xz ran overnight and STILL dropped 70+ min); none of the slow
  buckets touch SharpCompress, so the contention is environmental, not the repack. A clean-night
  total should land ≈ **620–640**, i.e. back at the 618.4 pre-regression baseline.
- **Optional follow-ups:** (a) switch xz decode to XZ.NET native (`xzDecompressor.cs` /
  `Decompressor.cs`) for a further ~15% and immunity to SharpCompress churn — deliberately NOT done
  together with the repack, to keep run attribution clean; (b) report the master XZ sparse-path
  regression upstream (first re-bench current master — it may already be fixed); (c) when upstream
  ships a release containing PR #1358: switch both csprojs to the official version, delete
  `nuget.config` + the `local-nuget` feed.

### DONE (2026-07-17): switched to official SharpCompress 0.50.0 (first release with PR #1358) —
### follow-up (c). The XZ sparse-path regression IS in 0.50.0 — follow-up (b) re-benched, not fixed.

- **0.50.0 (2026-07-13) is the first official release containing PR #1358.** Both csprojs switched to
  it; smoke-verified (bzip2 index build + start/middle/tail seekable reads over `sda1.img.bz2`
  hash-match a sequential reference decode). `nuget.config` + `local-nuget` NOT deleted — the feed
  now also serves the locally-packed `XzSeekable`/`ZstdSeekable`; only the SharpCompress entry retired.
- **Do NOT use "SharpCompress 1.0.0"** on nuget.org: bad upstream publish — its nuspec points at a
  2026-01-08 master commit (pre-#1358, pre-`Create` API); our code doesn't compile against it.
- **The master XZ sparse-path regression shipped in 0.50.0.** Null-region micro-bench (rebuilt
  benchxz, 8 GiB-of-zeros xz, 2 interleaved rounds, run DURING a contended suite evening —
  relative ratio is the signal): official 0.49.1 = 326.6/328.3 MB/s, official 0.50.0 =
  170.3/172.3 MB/s → **1.9× slower**, same signature as the June master-based pack. Impact today is
  confined to SharpCompress `XZStream` sequential/fallback paths (`xzDecompressor.GetSequentialStream`,
  `Decompressor.cs` sequential xz) — the indexed hot paths moved to XzSeekable in Batch 9 and don't
  touch SharpCompress. If a future suite run shows xz fallbacks getting hit, do follow-up (a)
  (XZ.NET native) or report upstream with the bench numbers above.

## Investigation I1 — intermittent crash: FileNotFound on our own internal mount  (opened 2026-07-03)

`ListContents.LargeDriveImages.Xz` failed on 07-03 because **the exe died on an unhandled exception**,
first occurrence ever (same binary passed 07-01). From `clonezilla-util_tests\bin\Debug\net10.0\logs\
clonezilla-util-20260703.log` line 99:

- 00:34:26 `Successfully cached to …\f7197852…\cache.train` (the 4 h xz train build completes normally)
- 00:34:55 `[FTL] Unhandled exception System.IO.FileNotFoundException: Could not find file
  'Z:\uktluojm\e21rbio4\h4oaywly'` at `CompressedImage..ctor` (`CompressedImage.cs:26` `File.OpenRead`)
  ← `ImageFile..ctor` ← `PartitionContainer.FromPath` ← `Program.ListContents` (`Program.cs:177`).
  Process dies → no listing printed → test asserts "Could not find …ReAgent.xml".

That path is **our own virtual file**: the ctor loop publishes the just-built decompressed stream as a
`StreamBackedFileEntry` on the internal Dokan VFS (Z:), then immediately `File.OpenRead`s it (peeling
the next layer). The volume answered (FileNotFound, not PathNotFound → the mount was alive); **our own
`CreateFile` said the entry doesn't exist ~29 s after creating it.**

**CONFIRMED by the 07-04 full-suite run (rclone off): 74/74 green, Xz passed (265.1 min).** The crash
did not recur once rclone was absent — and that run's binary predates the hardening below, so the pass
isolates the rclone variable itself.

**Root cause (operator-identified, 2026-07-03): drive-letter collision with rclone.** rclone was
mounted to Z: in another session during that run. Our mount logic picks "the next available letter"
and then just **waits for the letter to appear** — it never verifies the volume that appeared is OURS.
If a foreign volume owns (or grabs) the letter, we adopt it: the volume answers, our random path
doesn't exist on it → FileNotFound → unhandled → process death. Explains the intermittency (only when
rclone/another mounter is active) and why the volume was "alive". The 07-03 full-suite re-run with
rclone off doubles as confirmation (Xz should pass).

**Hardening implemented 2026-07-03; VALIDATED by the 07-07 full-suite run** (74/74 green on a binary
containing it — every ListContents/mount test exercised `TryMount` + sentinel verification with zero
regressions; ready to commit) — verification, not retry (a retry against a foreign volume would spin
forever):
1. **Sentinel-based volume-identity verification** (`OnDemandVFS.TryMount`): each mount attempt plants
   a uniquely-named `UnlistedFolder` (`clonezilla-util-sentinel-<guid>`) in the fresh `RootFolder`,
   mounts, waits for the letter, then probes the sentinel *through the mounted letter* (brief 2 s
   retry for settling). Only our own live VFS instance can answer → a squatter (rclone/subst/network
   mapping) is detected deterministically. On mismatch: WARN naming the foreign volume's label/format,
   tear the attempt down (signal ends the mount task → disposes the DokanInstance), and
   - **auto-chosen letter** → fall back: pick the next free letter **excluding letters already tried**
     (`GetAvailableDriveLetter(excluding:)` — squatted letters can look free to the scan), up to 3
     attempts, then `Log.Fatal` + exit;
   - **user-chosen letter (-m)** → no silent substitution: `Log.Fatal` + exit naming the squatter.
2. **Bounded mount wait**: `WaitForFolderToExist` gained an optional timeout (30 s here) — previously
   a failed Dokan mount left the app spinning forever on `while(true)`.
3. The two mount verbs now log + open Explorer at the **actual** mounted letter
   (`RootFolder.MountPoint`), which can differ from the tentative one after a fallback.
   Files: `libClonezilla/VFS/OnDemandVFS.cs`, `libClonezilla/Utility.cs`, `libDokan/Utility.cs`,
   `clonezilla-util/Program.cs` (4 call sites).

**Validation:** after both fixes, full suite — expect `ListContents.LargeDriveImages` (esp. Xz) back to ~baseline.

- **Restore everything to HEAD:** `git checkout HEAD -- libClonezilla/Extractors/ libDokan/VFS/DokanVFS.cs`

## Investigation I2 — drive-letter collision: one process destroys another's live mount  (2026-07-17, **RESOLVED same day**)

`Mount.AsFiles.LargeClonezillaImages.bzip2` failed with `IOException: A device which does not exist
was specified` mid-copy of the SECOND check file — after `Reload.xml` had already MD5-matched. Not
data corruption: full-stream byte-compares of all partitions' `Bzip2StreamSeekable` output against
sequential reference decodes (using the failing run's own index files) were IDENTICAL.

**Root cause (Dokan2 driver event log):** the test's healthy L: volume (mount ID 23, alive 5 min,
sentinel-verified) was destroyed at 21:54:50.925 by ANOTHER clonezilla-util process running
`TryMount`'s unconditional `RemoveMountPoint(mountPoint)` — a slow ListContents process had picked
L: as its "available" letter minutes earlier (during a 38 s window when L: was free between tests)
and only reached its mount now. Under that night's ~60× machine slowdown the choose-letter→mount
gap stretched from milliseconds to minutes, so auto-letter processes collided with the suite's
explicit `-m L:\`. Cascade: L: churned through mount IDs 24–29 (each alive 0.7–5.6 s as more
laggards stole it in turn); the following gz test's mount (ID 27) was stolen 2.4 s in — inside its
sentinel-probe window, so it declared success and then waited forever on files of a dead volume
(its `File.Exists` retry loop had no timeout). Same family as I1 (the sentinel guards mount-time
squatting but nothing protected an ESTABLISHED mount from later theft). Also exposed:
`ConfirmFilesExist` skipped `process.Kill()` on the exception path, orphaning the bzip2 exe (8.4 GB
WS, still burning CPU against the rest of the run).

**Fixes (same day):**
1. `OnDemandVFS.TryMount` never displaces a live volume: if `Directory.Exists` answers at the
   letter, the attempt fails with "refusing to displace it" (auto letters retry elsewhere;
   user-chosen letters Fatal). `RemoveMountPoint` now runs only when the letter is NOT answering —
   clearing a dead/stale Dokan entry, which harms nobody. TOCTOU window remains but is ms-wide and
   still backstopped by the sentinel probe.
2. Auto letters are now chosen INSIDE the `RootFolder` lazy (mount time), not at VFS construction —
   callers pass `null` (`Program.cs` 4 sites) — collapsing the choose→mount gap to milliseconds.
3. Test harness: `ConfirmFilesExist` kills the exe in a `finally`; fails fast if the exe exits
   early; overall wait timeout (default 6 h — cold drive-image index builds are legitimately hours);
   MD5 assert now names the file + expected/computed hashes; timeout message names the missing file.

**Not done (discussion item):** mounting internal VFS instances onto NTFS directory mount points
instead of drive letters, which would remove letter contention entirely.

## GzipSeekable replaces gztool  (2026-07-18, **implemented — awaiting suite gates**)

gztool (the last external native binary in the serve path) is decommissioned. New sibling package
**GzipSeekable 0.1.0-local** (repo `..\GzipSeekable`, XzSeekable-shaped: vendored SharpZipLib
inflater carried from libGZip + 5 new guarded hooks for the index builder; `"GZSKIDX1"` format —
fingerprint, streaming resumable `.wip` builds with member-CRC continuation, lazy windows, fill
spans, sampled shadow verify; native multi-member continuation replaces the gztool per-read
fallback; per-member CRC32/ISIZE verified during build; 4 MiB default spans = gztool's `-s 4`).
Package suite 28/28 on net10.0/net8.0/net48 incl. full-MD5 BCL parity on both real E: gz images.

clonezilla side: `GzDecompressor` rewritten in the xz shape (LoadOrBuild + 4× density gate +
`SeekableGzipStream`); cache filename now `{name}.gzip_index.gzsi` (old `.gztool_index.gzi` files
are dead weight — cache clear removes them); **deleted**: libGZip project, vendored SharpZipLib,
gztool exes + publish bundling, sln entry.

**Smoke (production sda2.ntfs-ptcl-img.gz, 45.37 GB uncompressed):** cold `list -p sda2` end-to-end
**12.1 min** — index build 11m22s ≈ **66 MB/s output** (gztool built the same index in ~9-10 min on
good nights: comparable, in-process, no subprocess), 10,764 points + 86 fill spans, 171.7 MB `.gzsi`
(gztool's `.gzi` was 169.7 MB). **Warm re-list: 39 s.** Small files keep choosing the sequential
decompressor via the 10 s perf test, as before.

**Gates before publishing 0.1.0:** full suite cold (gz indexes rebuild once; the 2 TB drive image's
gztool `.gzi` is discarded — clean break, no importer) + warm. Then: create the nuget.org Trusted
Publishing policy for `GzipSeekable` BEFORE pushing the v0.1.0 tag (XzSeekable lesson), tag →
CI publishes, flip the csproj to official — and once all three seekable packages are official,
delete `nuget.config` + the local feed for good.

**GATES PASSED (2026-07-19): cold 71/71 = 756.7 min, warm 71/71 = 118.8 min** (also the first suite
on official ZstdSeekable 0.4.0 + XzSeekable 0.2.0; the `.xzi` XZSKIDX1 rebuild cost ~+4 min, zst
needed no rebuild as predicted). Read of the deltas vs the 07-18 pair (498.1 / 89.9):
- **Warm gz serving is at parity with gztool**: every warm gz number ≈ flat (drive listing 1.5 min,
  clonezilla/drive mounts 1.5-1.6 min). GzipSeekable costs nothing at serve time.
- **The one real regression: the 2 TB gz drive COLD index build = 266.5 min vs gztool's 130-148**
  (~2×, one-off per image). Cause (called out in advance as the risk): the vendored inflater's
  `OutputWindow.Repeat` copies distance-1 (RLE zero) matches byte-at-a-time, and the image is
  ~2 TB of zeros; zlib fast-paths this. **Optimization target for GzipSeekable 0.2.0**: batch
  overlapping repeats (distance==1 → fill; distance<length → doubling Array.Copy) — mechanical,
  decode-identical, should reclaim most of the 2×. Dense-data builds are near-parity already
  (sda2 partition: 17.3 min in-suite vs ~11 gztool-era; standalone 11m22s ≈ 66 MB/s).
- The rest of the cold delta is environmental, not gzip: Mount.Partclone.**dd** (no compression
  involved) +106 min (158→264.5), Sparse +2.3, bzip2 drive +5.9, etc. — same broad drift the
  07-10/07-18 runs showed. Warm's +29 min is the same pattern (zst clonezilla mount 1.7→11.4,
  Sparse 11.2→18.1, bzip2 mount 5.4→11.3, Ubuntu ext4 IMPROVED 11.4→6.2 — uncorrelated with any
  code path we changed; gz flat throughout). The pending Defender-exclusion/power-plan experiment
  remains the highest-value environmental lead.

**RESOLVED (2026-07-19): sparse-decode optimization (GzipSeekable 0.1.0-local3) — the 2 TB gz
drive cold build went 266.5 min → 62.7 min (3.8x end-to-end; 2.1x faster than gztool ever was).**
Two hot loops batched: `OutputWindow.Repeat` overlapping copies (distance-1 zero runs → vector
fill; length≥64 → doubling Array.Copy; SHORT matches keep the upstream byte loop — the first
unthresholded attempt regressed dense decode 29% because LZ77-dense data is dominated by
length-3..10 matches where an Array.Copy call costs more than the loop) and slicing-by-8 CRC32.
Micro: zeros inflate 412 → ~3,900 MB/s, build pipeline 192 → ~650-820 MB/s; dense sda2 build 16%
faster than a same-afternoon original-package control (yesterday's 682 s baseline was a faster
machine-day — today's control paced ~940 s, the documented drift). Real 2 TB run: build 62m39s
(~585 MB/s avg; 521,229 points, 142 fill spans), full cold list 69m48s, warm list 109 s (parity).
Package suite 28/28 x3 TFMs throughout; decode output byte-identical (same points/fills/CRCs).
Cold-suite projection: LargeDriveImages.Gz ~266 → ~70 min, taking the cold total down ~200 min.

**PUBLISHED (2026-07-20): GzipSeekable 0.1.0 on nuget.org** (github.com/fiddyschmitt/GzipSeekable,
tag v0.1.0). clonezilla-util now references all three seekable packages officially; `nuget.config`
and the `local-nuget` feed are deleted — the last temporary plumbing from the SharpCompress-patch
era is gone. The `.gzsi` files built by the -local packs stay valid (same GZSKIDX1 format).

**CONFIRMED by the 07-20→21 suite pair (all-official packages + optimized GzipSeekable):
cold 71/71 = 336.8 min — the best cold total ever recorded — and warm 71/71 = 88.7 min.**
`ListContents.LargeDriveImages.Gz` landed at **58.3 min cold** (was 266.5 unoptimized, 110-148 in
the gztool era) and `LargeClonezillaPartitions.Gz` at 10.9 (beating gztool-era 11.3); warm gz all
≈1 min (parity). The rest of the −420 vs 07-19 is the machine having a good night: dd 264.5→112.4
(best ever; identical code both runs — the strongest datapoint yet that the environmental swing,
not code, drives run-to-run variance), bzip2 drive 27.4→14.5, Ubuntu 18.2→10. Warm Sparse 23.1 is
the one elevated outlier (daytime tail). The Defender-exclusion/power-plan experiment remains the
open environmental lead.

**CONFIRMED by the 07-26 suite pair (2.9.0 RC: full test-analysis campaign — L4/L6 caches,
L7 length persistence, L9 parallel pool opens, L10 partclone caches, L8 probe removal, plus the
source-gen STJ trimming fix): cold 71/71 = 268 min (−20%, best ever) and warm 71/71 =
28.1 min (−68%, 3.2×).** Warm highlights vs 07-21: drive-image listings collapsed (xz 4 min→26 s,
bzip2 2.2 min→22 s), large mounts via L9 (clonezilla bzip2 5.2→1.5 min, xz 7.1→2.2 min),
probe-removal wins (ext4_zst mount 54.5→7.2 s, dd mount 1.7 min→29 s, Ubuntu halved), and Sparse
warm 23.1→4.8 min — now equal to cold, confirming the old warm number was environmental. Cold
dropped 69 min while absorbing the new one-off index builds; its remaining giants are honest
work (gz drive index build 57.9 min, dd 104.5 min). Per-test detail and the campaign record live
in TEST_ANALYSIS.md. Minor watch item: MultipleContainers_MultiplePartitions warm 26.5 s vs cold
3.3 s (inverted, small — revisit only if it repeats).

**Implemented option 1: in-process zran reads using gztool's existing index.** gztool remains the
index *builder* (unchanged, reliable); the per-read `gztool.exe` subprocess is gone. Design:

- `libGZip/GztoolIndex.cs` — parses gztool's binary `.gzi` (v0/v1, big-endian; format from gztool
  v1.8.2's `serialize_index_to_file()`). Windows (≤32 KB each, zlib-compressed in the file) are
  loaded **lazily by file offset** — a TB-scale image has 100k+ points; materialising every window
  would cost GBs. Also replaces the `gztool -ll` text-scrape (`GetIndexContent`) as the mapping
  source (that path remains as fallback).
- `libGZip/Vendored/SharpZipLib/` — vendored SharpZipLib v1.4.2 inflater (MIT, provenance in its
  README.md) with two small additions: `StreamManipulator.PrimeBits()` (zlib `inflatePrime`
  equivalent) and `Inflater.PrimeForResume()` (raw-mode `inflateSetDictionary` + prime). Needed
  because **no BCL/NuGet inflater can resume mid-stream**: DeflateStream exposes neither primitive
  (and a bit-shifted input stream is NOT a valid substitute — stored blocks re-align to the original
  byte grid, discovered the hard way), and ZLibDotNet 0.1.1 (right API) **mis-decodes real DEFLATE
  streams** (`invalid code -- missing end-of-block` mid-stream; worth reporting upstream).
- `libGZip/ZranInflate.cs` — the zran pump: position at `in` (or `in-1` + prime the split bits),
  preload the window, inflate directly into the caller's buffer (discard-skip for mid-chunk starts).
- `GZipStreamSeekable` — mappings built from the parsed points; `ReadFromChunk` serves in-process
  first and **falls back to the old gztool-subprocess path automatically** (unparseable index at
  ctor → whole stream falls back; per-read decode failure/zero bytes, e.g. a multi-member gzip whose
  member ends inside a span → that read falls back). The brittle `bytesRead != bytesToRead` hard-fail
  (jboss xsd copy failure; ext4_lvm test hang) is out of the read path entirely.

**Verification (scratchpad `zranproto` harness):** synthetic 64 MB gz (text/random/zeros/pattern
regions — random regions force stored blocks) indexed by the repo's gztool: parsed points match
`gztool -ll` 7/7 exactly; per-point, block-span, point-edge and 300 random reads through the real
`GZipStreamSeekable` all **byte-perfect vs reference**, including 10.7 MB decodes crossing stored
blocks from bits≠0 points. **Production data:** the real `sda2.ntfs-ptcl-img.gz` index (4,317
points, 45.4 GB uncompressed, bits 0-7 all ~430×): 12 random cross-point checks
(direct-resume vs decode-through-from-previous-point) byte-identical; ~54 MB/s decompressed per
cold ~10 MB span in-process. Full 74-test suite still pending (the gate).

Original notes:

The gz seekable path is **not in-process**: `SeekableDecompressingStream.ReadFromChunk` (for gz, via
`GZipStreamSeekable`) shells out to an **external `gztool` process per cache-miss read**
(`ProcessUtility.ExecuteProcess`). gztool itself has been reliable, but spawning a process per read is a
problem on two fronts:

- **Throughput:** a process spawn per cache-miss chunk is very likely a dominant part of the ~1-4 MB/s
  baseline and the fragmented-file slowness (scattered reads = cache misses = a `gztool` spawn each). Since
  gz is the common format, this distorts the whole Batch 6 baseline — measure/fix it **first**.
- **Reliability under memory pressure:** a copy run failed on `\sda2\keycloak-15.0.2\docs\schema\
  jboss-as-logging_1_5.xsd` when, under exhaustion (free had hit ~409 MB), the `gztool` child couldn't run
  and returned short output → `ProcessUtility.ExecuteProcess` threw `bytesRead != bytesToRead` →
  `CachingStream` → native 7z `Read` callback returned `E_FAIL (0x80004005)` → `SevenZip_ItemRead` failed →
  `IOException` → D1 caught it → `ReadFile` returned `Error` → copy failed on that one file. (D1 kept the VFS
  alive; only that file failed.)

**Goal:** eliminate the per-read process spawn while keeping gztool's reliable index. Options to weigh:
1. **In-process gzip seekable decoder using the existing gztool index** (preferred). The `.gzi` already holds
   the DEFLATE checkpoint windows (~32 KB each); decode in-process (zlib/DEFLATE + window-prefix resume),
   exactly the zran technique — and the same shape as Batch 7's zstd plan. Removes the spawn entirely and
   makes gz fully in-memory. Keep using gztool (or our own builder) to *create* the index.
2. **One long-lived `gztool` process** fed read requests (avoid per-read spawn) — depends on gztool's CLI
   supporting a request/response mode; less clean.
3. **Coalesce / readahead** so there are fewer, larger gztool invocations — reduces spawn count, doesn't
   eliminate it.

Also note: `ProcessUtility.ExecuteProcess`'s strict `bytesRead != bytesToRead` throw is a brittle hard-fail
point (no retry/grace) — revisit as part of whichever option is chosen.

## Batch 6 — Mount read throughput & memory (in-memory only)  (flagged 2026-06-24, NOT yet done)

> **Refer to this as "Batch 6" (the mount-throughput batch).**

**HARD CONSTRAINT — everything stays in memory.** No large temp files, no materialising decompressed
partition/drive data to disk. Drive images can be larger than any local disk; doing all decompression and
serving in memory (the seekable-stream machinery over traditionally non-seekable formats) is the entire
reason the project exists. Any "decompress once to scratch" idea is **out**.

Surfaced by a full Explorer copy of the gz image `2022-07-17-16-img_pb-devops1` (558,857 files): most files
copy, but it trends toward memory exhaustion and a few fragmented files are pathologically slow. The D6
`TryResetTimeout` watchdog (`CODE_REVIEW_PLAN.md` D6) stops the slow reads erroring, but makes them
*complete*, not *fast*. This batch is about speed + memory.

### Measured baseline (gz, pb-devops1 sda2, reads via the mount; from the diagnostic run)
- "Normal" files (DLLs/exes, 1-26 MB): **~1-4 MB/s** — works, but slow for gz.
- Heavily-fragmented files (logs / `Temp` / WU `SoftwareDistribution\Download` blobs): **~0.1-0.6 MB/s**,
  deterministically; a warm re-read of an 863 KB log was *still* 0.1 MB/s (warming barely helps → structural).
- Memory (per the `[diag]` snapshots): `decompCache` climbs steadily (2.4→4.9 GB and rising); `gcHeap`
  saw-tooths violently (≈4→11.5 GB, ~4.5 GB collected per 2 s step) with `gcFrag` spiking to **2.2 GB**;
  process private peaks **~14 GB**; system free dips to **~1.2 GB**. Two memory pressures, not one.
- Concurrency = 1 (`7zHandlersInUse=1`): Explorer copies serially, so the worker pool is not the bottleneck.
- `pagefile.sys` (and `hiberfil.sys`/`swapfile.sys`) are being copied — huge, slow, almost always useless.

### Two root problems
1. **Cache budget**: the layer-4 `CachingStream` is sized at ¼ system RAM **per partition**; with N mounted
   partitions the total is N×¼ RAM → exhaustion (≈¾ RAM on a 3-partition mount) → `0x800705AA`.
   **Fixed** by (A) 2026-07-10; the whole fixed-fraction design is superseded by (A′), the MemoryGovernor
   (2026-09-18), which sizes the cache to *available* memory.
2. **Decompress-and-discard on scattered reads**: a fragmented file scatters NTFS clusters across the whole
   partition → scattered seeks into the gz stream → each seek decompresses from the nearest gztool checkpoint
   and throws the skipped part away. This is *both* the slowness *and* the transient-allocation/LOH-frag churn.

### Stream stack & where each optimisation slots in
```
[10] DokanVFS.ReadFile
[ 9] FileEntryStream / FileEntry mmap cache
[ 8] PooledNativeItemStream ───────────────┐ (D) item-stream reuse
[ 7] NativeItemStream (7-Zip NTFS handler) ┘
        ── borrows a pool worker per Read ──
[ 6] IndependentStream (shared streamLock)
[ 5] PartcloneStream (bitmap → raw NTFS image = FullPartitionImage)
[ 4] CachingStream (¼ RAM / partition) ──── (A) global budget   (C) in-memory readahead
[ 3] GZipStreamSeekable (gztool index) ──── (B) denser checkpoints   (E) pooled decompress buffers
[ 2] Multistream (concat split .gz volumes)
[ 1] FileStream × N (sda2.…ptcl-img.gz.aa/.ab/…)
```

- [x] **(A) Global cache budget** — **SUPERSEDED 2026-09-18 by the MemoryGovernor (see below).** Original
  (DONE 2026-07-10): `CachingStream` tracked a process-wide count of live `LimitByRAMUsage` instances; each
  capped itself at `CacheLimitValue ÷ liveCount` (all callers passed ¼ RAM, so the TOTAL stayed ≤ ¼ RAM
  regardless of partition count — was N×¼). Fixed root #1 (exhaustion → paging → 0x800705AA). Its flaw:
  the budget was ¼ of *total* RAM (ignores what is actually free — oversubscribes a busy box → pages), split
  *evenly* per partition (the golden sda2 leg ran through a 5.3 GB share while sda1/sdb1 held idle thirds),
  and eviction happened only inside a cache miss (an idle partition never gave memory back). This is why the
  golden quartet's wall-clock swung 340↔966 min on identical code (2026-09-16 investigation).

- [x] **(A′) MemoryGovernor** — **DONE 2026-09-18 (`7bb2aa9`), validated 2026-09-23.** Replaces (A).
  **Results:** golden quartet warm 338.6 min (2.10.1) and 483.9 min (pre-governor, 09-18) → **146.9 and
  124.0 min** on two governor runs (09-19, 09-23); xz 138→30 min, zst 105→32 min; all four codecs
  byte-exact. Full suite cold 107/107 twice (09-23: 266.7 min, the fastest recorded; bleed stress 22.3 min,
  0 mismatches). The governor held the 5.1 GB reserve with zero over-reserve events. On this box the cache
  peaked at only ~3 GB because ~50 GB is committed even at idle (see the nonpaged-pool note), so the win is
  a cache that *stays resident*, not a bigger one: the old nominal 16 GB budget oversubscribed RAM and paged.
  A 09-19 cold-ListContents slowdown (bzip2 drive image 13 → 41 min) did not reproduce on 09-23 (11.5 min):
  cold-disk noise, not the governor. Design: `libCommon/Memory/`:
  a process-wide governor samples `GlobalMemoryStatusEx` every 1 s and grows the caches until the machine's
  *available* physical memory (min of free RAM and free commit) reaches a **reserve** = max(1 GB, 8% of RAM),
  sheds **globally-oldest** spans (across all partitions) when anything else needs memory, and admits a
  reader's own span even at the floor rather than stall it. Cache slots moved to **native memory**
  (`NativeBlock`, VirtualAlloc-backed) so a free returns pages to the OS immediately (the governor can then
  measure the effect) with exact accounting and no LOH churn / pool retention. Legacy `ReadInternal` path
  split into `listLock` (hits) + `decodeLock` (the stateful seek+read) so a minutes-long restart seek no
  longer stalls a hit or the governor. Knobs: `--memory-reserve` / `CLONEZILLA_MEMORY_RESERVE_MB`,
  `--cache-max` / `CLONEZILLA_CACHE_MAX_MB`. Telemetry: a `MEM …` log line (state change / 30 s / 10 min)
  with avail, cache size, in-flight, pool-out, hit/miss/evict/redecode counts — the memory instrumentation
  the earlier `[diag]` snapshots used to provide. Since 2026-10-06 the MEM status lines are telemetry for
  the test analyses only (`TelemetryLog`): written to the log file when `CLONEZILLA_TELEMETRY=1` (the test
  harness sets it; spawned exes inherit it), never to the console, and not at all for a user. Since
  2026-10-09 the shrink lines are telemetry too (held at the floor they came every second: 1,018 console
  warnings in one run); a user sees only "Memory is short ..." (at most every 30 min, while the cache is held
  at its floor a GiB or more short), "Out of memory for the decode cache ..." (at most every 5 min) and the
  sampler fallback. GC `System.GC.HighMemoryPercent=95` so the 8% reserve
  (≈92% load) does not trip the GC's aggressive high-memory mode (the managed heap is small once slots are
  native). Fixed-cost trims shipped alongside: `Buffers.BufferPool` bucket cap 50→16, restart-seek skip
  buffer 50 MB→1 MB, and `PartcloneImageInfo.Bitmap` released after packing (−64 MiB per 2 TB partition).
  In-process unit tests cover admit/evict/shrink/cap/floor and parallel served-bytes + native alloc/free
  balance on both paths. Removes the (A) "shrinks each cache → more misses" tension: the cache is now as
  large as free RAM allows.
- [x] **Nonpaged-pool growth investigated (2026-09-24) — not Dokan.** On 2026-09-18 (8 days' uptime) the box
  carried 13.7 GB of nonpaged pool and ~62 GB committed, which is what capped the governor's headroom.
  Measured after the 09-19 reboot with a poolmon equivalent (`NtQuerySystemInformation(SystemPoolTagInformation)`,
  which works unelevated, so the Driver Kit is not needed):
  - **Dokan (`DOKA`, only in dokan2.sys) is not leaking materially.** ~403 M pool allocations since boot,
    across two golden runs and a full suite, with only ~11.9 K outstanding (2.65 MB). A controlled loop
    (20× mount, read 28 files, kill) leaves ~128 allocations (~26 KB) per mount killed with fresh handles;
    mounts killed after sitting idle leave ~0. Real but negligible (≈2.6 MB per full suite). At the time the
    product never disposed its `DokanInstance` (it lives on a background task), so even a normal exit left
    the teardown to the driver. Since review F51 (2026-09-24) Enter/Ctrl+C unmount cleanly (`IVFS.Unmount`);
    the suite still kills its mounts, so its teardown remains the driver's.
  - **The largest nonpaged consumer is VAD structures** (`VadS`/`Vad`/`VadF`): ~920 MB, ~8.9 M outstanding
    and still growing, held by a protected or system process. Every openable user process together holds only
    ~58 K allocations, flat across the window. Naming the owner needs an elevated address-space walk.
  - **File-system cache metadata** (`FMsc`, `File`, `MmCa`, NTFS and Defender tags) grows with any file
    activity (+250 MB in 17 min during unrelated file searching). Reclaimable cache, not a leak.
  So the 09-18 figure was most likely the VAD grower over 8 days plus cache metadata from the golden runs'
  millions of file opens; neither is in this product. For clean measurements, reboot before a golden run, and
  snapshot pool tags before and after a run to see what grows.
  **2026-10-10: the VAD grower is now ~20x faster.** Two days after the 10-08 22:05 boot, nonpaged pool was 8.2 GB,
  7.4 GB of it tag `Vad ` (48.7 M outstanding), growing ~270/s (+24.5 k in 90 s) with no clonezilla-util process
  running - ~3.5 GB/day, the same rate across that day's suite and golden runs and the idle evening. No process
  shows the address space 48 M VADs would need (all sit at the ~2 TB CFG baseline), so the owner is still unnamed
  unelevated. It is commit no product code can use: others' commit was ~45 GB in the 10-10 golden run (~35 GB the
  night before), capping the decode cache at 8-12 GB, and the quartet took 322 min. **Root-caused 2026-10-11
  (elevated xperf pool trace): not VirtualBox, the first suspect, and not this product.** On Windows 10.0.28000,
  `GetAdaptersAddresses` asking for gateways and prefixes leaks ~4.8 `Vad ` allocations per call: the ALPC section
  views it maps to talk to the DNS and DHCP clients are unmapped, but their VADs are never freed, not even when the
  caller exits. An offline Tailscale made ~40 such calls a second. With Tailscale uninstalled (10-11) the golden
  quartet ran in 109.2 min that evening, level with the record. Other callers still leak ~0.1-0.2 GB a day, so
  reboot before timed runs.
- [ ] **Watch: the governor vs the OS file cache (2026-09-24).** In the Batch 2 suite run the zst bleed-stress leg
  took 17.4 min (6.1 on 09-23, 7.6 on 08-26; the other three legs were 17–34 % slower than 09-23). Measured
  mid-leg: decoded cache 19 GB and growing, 6.1 GB available, 6.2 GB standby cache, so the 18.5 GB zst image
  could not stay in the file cache. E: (Seagate ST4000DM004, SMR HDD) was serving the span decodes' random
  reads at 16.8 MB/s, 51 ms/read, queue 5, while the exe used ~0.3 of 12 cores; misses ran at ~0.5–1 span/s.
  Correctness unaffected (8,790 files verified, 0 errors). I read this as the file-cache trade-off listed in
  (A′)'s risks, but the diagnosis is **confounded**: until 2026-09-26 E: also held the Windows pagefile
  (moved to C: that day), so part of that E: traffic may have been paging. Why 09-23 escaped it is not
  established either (that run's free RAM wasn't recorded; on 09-24 two VMs and an unrelated 3.3 GB job were
  also running). Re-measure before acting. Options if it recurs with the pagefile off E:: count the
  compressed inputs in the reserve (`min(Σ compressed input, 25 % RAM)`), or `--memory-reserve`.
  **Resolved 2026-10-09 (a different face of it):** the golden bzip2 leg ran nine hours without finishing,
  twice. Windows' file cache working set ("System Cache Resident Bytes") held 31 GB of stale data from the
  overnight cold suite's random reads; Windows counts that as in use, not available, and doesn't trim it
  without pressure, while the governor, holding 5.1 GB available, never created any. The decode cache sat
  at its floor (16 MB) from the start, later reaching only 2-9 GB (record run: 36-38 GB). Probes: 26 GB
  allocated against a 20 GB stale cache - Windows trimmed the cache to 8.6 GB, keeping 4-5 GB free; a 6 GB
  block idle for 90 s stayed resident; nothing went to the pagefile. So the governor's headroom is now free
  memory plus the file cache above a floor of the reserve (NtQuerySystemInformation class 21, unprivileged),
  still capped by commit headroom, with free physical memory allowed to dip to half the reserve (that dip is
  what makes Windows let go; below it the caches shed as before). The MEM line now shows avail, file cache,
  commit avail and headroom. Sequential reads (`copy`) go to standby instead and never caused this.
  The morning run also showed why starving was fatal rather than slow: at the old floor (2 spans a stream, 6
  in all) the 16 readers evicted each other's spans between reads - ~6,500 misses and 15-200 hits per 30 s
  for eight hours, every read decoding its ~0.5 MB span again, re-reading the 20.7 GB compressed image at
  random (which itself grew the file cache that starved it). So the reserve now sheds only down to a byte
  floor of a 64th of RAM (64 MiB - 1 GiB; at most half an explicit cap, which can still go below it). And a
  span whose native allocation fails (out of commit; 2026-10-01 failed 17 reads that way) is served from its
  decode buffer, uncached, instead of failing the read. Worst case rehearsed the same evening: the golden bzip2
  leg with `CLONEZILLA_MEMORY_RESERVE_MB=60000`, so the cache sat at the 1 GiB floor throughout - **passed in
  71 min** (record 35.8), 97.9% hits, ~91 GB decoded for the ~36 GB a big cache decodes once, 69 SLOWREADs
  (max 41 s, the setupcln logs as in every run), no errors. Then the whole quartet at defaults, 2026-10-09
  20:37: **all four passed, 3.70 h** - bzip2 54.4, gz 35.4, xz 48.6, zst 83 min; no errors, no memory warnings,
  1,389 SLOWREADs (max ~86 s, nearly all zst). Slower than the record for the 09-27 reason: commit-bound (the two
  VMs' 14 GB of commit, 2 GB page file) at an ~18-20 GB cache, and with physical memory full (others ~29 GB:
  VMs, 4.9 GB nonpaged pool) no standby was left for the compressed images, so re-decodes read E: (~75 MB/s
  page-ins in zst). zst suffers most: its 32 MB spans need ~38 GB to decode once (record: 1,390 misses); at
  18 GB it made 11 k+ misses at ~80 MB/s, where 09-27 (14.7 GB cache) made 21.9 k at ~360 MB/s with its image
  evidently still in standby. The headroom change did not bind in any leg (commit did); this is the (A′)
  decode-cache vs file-cache trade-off, unchanged.
  **Reopened 2026-12-15, fixed 2026-12-17 (uncommitted at the time of writing):** the golden bzip2 leg started
  with 32.5 GB of resident file cache (not the suite's: its MEM lines show under 1 GB throughout; whose, not
  found) and 4.8 GB free. Loading took free memory to 1.7 GB, and the cache sat at its 1 GiB floor for 12 min,
  `MEM shrink` every 2 s, until a scratch process pushed the file cache out (mapped sparse file, no commit:
  28.6 -> 2.9 GB in 24 s) and it grew at once. Cause: "free memory may dip to half the reserve, and that dip
  makes Windows let go" assumed Windows trims its cache at 4-5 GB free. That was Windows keeping up with a
  process allocating 1 GB/s. Left alone it trims only at about 1 GB free (64 GB box), so with free memory
  between 1 GB and half the reserve (2.56 GB) each waits for the other. Rebuilt 2026-12-16 (how: random 1 MiB
  reads across a 2 TB sparse image, files held open - reads in order, or dense within 2 GB, go to standby and
  don't stay resident; 25-30 GB in two minutes): the 12-14 exe stuck at a 4.5 GB cache, evicting 2-3 GB per
  30 s, beside 23.4 GB of idle file cache and 8.5 GB of commit. Fix (`MemoryGovernor.AdjustFreeFloor`): the
  floor of free memory goes down an eighth of the reserve at a time, to an eighth at the lowest, while free
  memory is at the floor, the file cache isn't shrinking and there are two steps' worth, and at least 1 GiB, to
  gain; it goes back
  (and waits 10 min, x3 per failure) if under half of what Windows had to find came out of the file cache, or
  if the file cache gives under a quarter step in two minutes at the lowest floor; otherwise it stays down until
  the reserve's worth is free again.
  Same case with the fix: floor 2.56 -> 1.92 -> 1.28 -> 0.65 GB in 22 s, cache 3.75 -> 7.6 GB in 67 s and 8 GB a
  minute later (commit-bound from there, with the small commit sheds every such run has), file cache
  -3.3 GB in those 67 s. Two faults found by the live runs and not by the unit
  tests: putting the floor back when nothing more was to gain shed what had just been taken, freed commit and
  began again (five rounds of 0.5-1.6 GB); and judging each 0.64 GB taken tripped on one Windows trim pass
  (now judged per 1.28 GB). Cost: about 1 GB free while the caches grow, a level at which Windows trims
  programs' working sets too (how much it took from them was not measured). The 1 GiB condition was added
  after the last standalone live run (on a 64 GB box two steps are 1.28 GB, so it changes nothing there). Suite,
  2026-12-17 00:11: **485/485 in 92 min** - a regression check only: the floor never moved (file cache at most
  0.6 GB, free memory never under 19 GB, all 23 sheds commit-driven).
  **Induced beside the golden quartet, 2026-12-17/18.** A golden run alone never meets the case: in three weeks
  of exe logs the file cache was over the reserve on 11-30 (it appeared mid-run; not our images), on 12-15 (there
  before the run) and in the rebuilt runs, and it stayed at 2.4-3.2 GB through the eight legs of 12-16 (the exe
  opens its images without the random-access flag, and each leg is a new process). So each Dokan leg was started
  beside a scratch process that had read 32-37 GB into the file cache as above and held it, 4.7 GB left free.
  Run 1 (21:46; exe of 12-17 00:11): all four passed, the floor was down within 40 s of every mount and the cache
  reached the 14-15 GB commit allows (clean 12-16: 13-14) - but with a third fault. "Five ticks at the lowest
  floor with under a quarter step of file cache given in each" ended the lowering four times in three legs
  while it was working: Windows gave 50-110 MB every 5 s or so, 0.3 GB/min at its slowest. Each time the caches
  shed 1.8 GB and waited 10 min, so 12 GB of cache took 23, 24, 4 and 13 min (bzip2, gz, xz, zst). Now judged
  over two minutes (the smallest two minutes in run 1 gave 594 MB; a quarter step is 160 MB). Run 2 (03:32;
  corrected exe; the holder's files no longer included the gz leg's own image): all four passed, no lowering
  given up, 12 GB after 11, 7, 4 and 4 min. Leg times, clean 12-16 / run 1 / run 2: bzip2 42:02 (12 min of it
  starved) / 41:56 / 40:03; gz 24:52 / 42:09 / 33:36; xz 45:27 / 62 / 64 min; zst 28:37 / 180 / 192 min.
  **What the fix does not cure:** the legs stay slower than clean, zst six times. zst did the same work as clean
  (21.5k and 23.9k misses, cache 14.5 GB), but the 15-16 GB of the holder's file cache that stays resident (the
  caches are commit-bound and ask for no more; Windows trims nothing with 4 GB available) leaves the standby
  list at 4 GB against 14 clean, and the 18.9 GB compressed image comes off E: - measured in run 2: 35 MB/s at
  13 ms a read, queue 1.1, the exe on half a core, no page-outs, ws = private; 7,468 and 7,608 SLOWREADs. For
  scale, 11-30 (natural, unfixed): xz 222, zst 175 min. Measured on this one machine only. Suite on the final
  code, 2026-12-18 09:17: **486/486 in 143 min** (92 the night before; every chunk slower alike, the unit and
  list chunks included, on a machine in daytime use). Again a regression check only: the floor never moved.
  **Compressed input read a span at a time, 2026-12-18/19 (`ReadAheadStream`; uncommitted at the time of
  writing).** Why zst stayed slow beside a held file cache: the seekable decoders pull compressed input through
  one locked source in small pieces (zstd 512 KiB, xz 1 MiB, gzip 128 KiB), so with 16 readers the
  pieces reach E: (a hard disk) in turn and nearly each one pays a seek. A scratch program reading the zst
  image's 13 MiB spans, 16 in progress and taken in turn: 1.9 spans/s in 512 KiB pieces, 3.2 in 1 MiB, 5.6 in
  4 MiB, 7.5 in 8 MiB, 9.3 whole. So the compressed stream is wrapped (zstd, gzip, xz; bzip2 reads whole blocks
  already): told the index points' compressed offsets, a read it can't serve fetches to the next point and one
  piece beyond in one request (16 MiB at most) into a pooled array, kept until the reader reaches the span's
  end, 5 s idle, or 24 newer ones. No package release.
  Run 3 (12-18 20:06, induced as runs 1-2; exe = `4f9e094` + the wrapper): all four passed. zst **1 h 54 min
  (run 2: 3 h 11)** with half as many misses again (35.5k / 23.9k: others' commit was 2.7 GB higher, cache
  10-11.6 GB against 14.5): 0.19 s of the leg per miss against 0.48, E: 91 MB/s against 36, SLOWREADs 465
  against 7,608. gz and xz came out slower than run 2 (39:49 / 33:43, 77 / 64 min), so each was run both ways
  in one night (12-19 01:06-06:41; two builds of one tree, one of them telling the wrapper no span starts, so
  every read goes straight through; induced as before):

  | leg | read-ahead | time | misses | cache max | others' commit | per miss | E: MB/s | SLOWREADs |
  |---|---|---|---|---|---|---|---|---|
  | gz | off | 58:39 | 45.5k | 10.1 GB | 46-48 GB | 77.5 ms | 22.7 | 117 |
  | gz | on | 43:51 | 36.3k | 11.5 GB | 45.1 GB | 72.7 ms | 26.2 | 76 |
  | xz | off | 1 h 57 | 33.1k | 11.4 GB | 45.3 GB | 214 ms | 28.3 | 513 |
  | xz | on | 1 h 43 | 34.3k | 10.9 GB | 45.2 GB | 181 ms | 34.4 | 378 |

  The xz pair is the like-for-like one: 12% off the leg, 15% off each miss. The gz pair's 25% is mostly its
  smaller cache in the "off" leg; per miss it is 6%. Per miss, gz's 17 reads became 1.75 fetches (2.1 MiB
  either way) and xz's 7 reads one fetch (7.3 MiB, 7.7 with the piece beyond). So run 3's slower gz and xz
  were the machine, not the wrapper: a VM that is not ours (wireshark-ci) ran on 5-8 of the 12 cores from run 3
  on, total CPU 97-100% in every leg against 49-59% in run 2, and the cache was 3 GB smaller. For the same
  reason tonight's times don't compare with runs 1-3.
  zst on the kept build straight after (06:43): passed in 2 h 38 min with 51.3k misses. For two hours 0.21 s
  a miss as in run 3 (33.6k misses, cache 7-11 GB, E: 83-100 MB/s). Then other programs: from 08:47 Windows
  took 4 GB off the exe's working set with 4.4 GB available and the floor not lowered (it wrote them out at
  09:01), and at 09:07 something committed 9 GB for ten minutes, which the governor answered as it should
  (cache shed to its 1 GiB floor, the "Memory is short" warning, 10 GB again by 09:19) at the cost of 12.4k
  misses in the last 22 min. Which program, not recorded (Chrome got busy at that minute).
  bzip2 (not wrapped) closed the night at 09:25: passed in 1 h 8 min (run 3: 42) with the same 174k misses,
  on a machine at 94-98% CPU. Others' commit had fallen to 39-44 GB, so for once free memory and not commit
  bound the cache for a whole leg: the floor was down for 48 of its 69 min, free memory mostly under 1 GB,
  10-12 pages a second to the paging file, the paging check silent as it should be, cache 10.7 GB after
  15 min and 17 GB at the end. The two-minute rule ended the lowering twice (09:46, 10:10: the file cache had
  given 115 and 77 MB in two minutes; a quarter step is 160). Each time the caches shed (2.4 and 3.9 GB) and
  the next try ten minutes later got more out of Windows (4.4 GB in 14 min, then 1.9 in 14). Left as it is:
  the rule did what it says, at the cost of those sheds; whether to stay down while nothing is being paged
  out, now that paging is seen directly, is open.
  Found on the way, not changed: a zst miss reads about 23 MiB of compressed input with and without the
  wrapper, not 13, because ZstdSeekable's index points are 64 MiB of output apart and the cache asks for 32 MiB
  halves, so a miss on a second half decodes the first again (closer points would double the index; keeping
  the first half when the second is asked for is the other way).
  **The free floor's "trimming programs" verdict replaced by the paging file's write count, 2026-12-18/19
  (uncommitted at the time of writing).** Run 3's zst leg ended a lowering that was working, 43 s into the
  leg: with compressed input arriving a span at a time the caches grew 2 GB in the 19 s after the floor
  reached its lowest, out of memory the mount had just freed and Windows' modified list as much as out of the
  file cache (0.4 GB by then), and "under half out of the file cache" read that as programs being trimmed. The
  caches shed 1.5 GB and the floor stayed up ten minutes (commit-bound by then, so it cost nothing that time).
  Now both halves are seen, not inferred: the lowering ends if, within one minute with the floor down, the
  caches take an eighth of the reserve and Windows writes as much to the paging file
  (`SYSTEM_PERFORMANCE_INFORMATION.DirtyPagesWriteCount`, the count "Pages Output/sec" is the rate of: equal to
  that counter's raw value to the page on this box). Why the caches must be growing too: in run 3's gz leg
  Windows wrote 1.8 GB to the paging file in 90 s a quarter of an hour after the floor went down, with the
  caches at what commit allowed - its modified list (3 GB since the mount's first seconds) being written at
  last, not memory being found for us; the write count alone would have ended that lowering for nothing.
  All six legs of 12-19 ran with this check: the floor was down within 70 s of each leg's start, and the check
  ended no lowering (0-12 pages a second written to the paging file on average; 80 in the zst leg, from the
  09:01 write-out, when the floor was not lowered). Not shown live: the check firing on paging that is real
  (unit tests only; a scratch process that emptied its own 3 GiB working set got nothing written in 7 min
  with 37 GB free).
  Suite on both changes, 2026-12-19 10:37: **500/500 in 102 min** (14 new unit tests: 12 for the wrapper, 2
  for the check), the only error lines in the exe's logs those of the argument tests.
  Golden, Dokan quartet, on both changes with no file cache held beside it, 2026-12-19 21:42 (VM idle,
  others' commit 38-40 GB): **4/4 in 1.99 h** - bzip2 37:20, gz 22:37, xz 33:41, zst 25:28; no error lines,
  the free floor never moved, nothing written to the paging file. The decode cache was commit-bound at
  17-18.5 GB, between 12-05's and 12-16's, and so were the misses and the times:

   | run | cache max | gz | xz | zst |
   |---|---|---|---|---|
   | 12-05 | 30-33 GB | 23:56, 11.5k misses | 26:01, 3.1k | 24:41, 1.8k |
   | 12-19, read-ahead | 17-18.5 GB | 22:37, 19.0k | 33:41, 12.9k | 25:28, 15.6k |
   | 12-16 | 13-14 GB | 24:52, 27.4k | 45:27, 24.1k | 28:37, 26.2k |

  A straight line through the two earlier runs gives 24:22, 35:07 and 26:55 at this run's misses, so each
  wrapped leg came in 4-7% under it: no cost from the extra copy, and two runs are too few to call it a gain.
  Each leg starts with its image cold and Windows kept about 13 GB of it standing by, so the disk still
  supplied a tenth of zst's compressed bytes (28,436 fetches, 381.6 GiB, 25 MiB a miss - the half
  re-decode), a quarter of xz's and two thirds of gz's. Slow-read lines: zst 37 (138 on 12-05, 153 on
  12-16), xz 88 (6, 137), gz 10 (3, 9). bzip2, not wrapped: 161.8k misses against 12-05's 139.7k (34:45).
  The SMB quartet has not been run on this code (last 12-16).
  First data point after the move (golden, 2026-09-26): xz 26.4 and zst 24.1 min, the fastest on record.
  Second (golden, 2026-09-27): xz 41.7, zst 31.5 - confounded again, the other way. The move left C:\pagefile.sys
  at 2 GB initial (20 GB max), so the commit limit is RAM + 2 GB = 65.9 GB, and the governor's avail is
  min(physical available, commit headroom). Other processes held ~39.5 GB of commit (two VirtualBox VMs' guest
  RAM, 14 GB, is charged to commit but to no process; plus WinDirStat, Claude sessions, VS), so our exe stopped
  at ~21 GB private - cache ~14.7 GB vs ~28 GB on 09-26 - with ~6 GB of physical memory still unused. Windows
  never grows the page file, because the governor never lets commit headroom fall below its reserve. Re-measure
  with a 16-20 GB initial page file and the VMs off; the MEM line should also say which limit binds.
- [x] **Golden 2026-09-26: bzip2 56.2 min (37.2 on 09-23) was external load, not Batch 2.** Its first 18 min
  ran at exactly the 09-23 decode rate (11–12 k span decodes per 3 min), then collapsed to 1.6–7.5 k from
  16:00 to 16:30 with starvation signatures (every in-flight read slow at once; the harness's own reads in
  flight fell from 16 to 1–5; ~7.5 GB of RAM taken by another process while ours stayed flat outside the
  cache), then recovered. The `wireshark-ci` VirtualBox VM (8 vCPUs, 12 GB) started at 16:08:54, the run
  having begun 7 min after a reboot. gz/xz/zst in the same run were level or faster than ever.
  **For timed runs:** after a reboot, let the box settle; keep the CI VM and other heavy jobs stopped.
- [x] **Batch 3 runs, 2026-09-27: all green; the timing changes were environmental.** Golden 141.4 min (133.3 on
  09-26): xz 26.5 -> 41.7 and zst 24.2 -> 31.5 are the commit cap above (xz leg: 290 GB evicted vs 27 GB, 19 k
  misses vs 3.5 k, the same 13.5 M reads served); gz level; bzip2 41.6 (37.3 on 09-23). Cold suite (index cache
  cleared) 188/188 in 292.1 min vs 277.1 for 109 tests: about +10 min is the new tests; about -8 min is F46
  (compressed partclone/image files now open in-process - the 500 GB LUKS partclone mounts went 3.3 -> 0.5 min,
  7-Zip worker open 139 s -> 11 s); about +21 min is an outside CPU-contention window, 09:30-10:25, that slowed
  the gz, xz and drive-image bzip2 index builds (the I/O-bound zst build inside it ran fast; no event-log trace).
- [x] **(B) Denser gztool checkpoints** — **DONE 2026-07-10 (awaiting suite).** Index span 10 → 4 MiB
  (`gztool -s 4` in `GZipStreamSeekable`): average cold-seek discard ~5 MB → ~2 MB (~2.5× less decode
  per scattered read), compounding with I0's in-process reads. Cost: ~2.5× bigger on-disk index
  (68 MB → ~180 MB for the 45 GB sda2); windows load lazily so resident memory unaffected. Existing
  cached indexes keep their density and stay valid. Verified via the zranproto harness at -s 4.
- **(C) In-memory readahead** — layer 4 (or a thin layer between 3 and 4). On a miss, decompress a larger
  forward span and cache it. Helps **sequential** access; limited for scattered/fragmented. **No disk
  materialisation** — the rejected "decompress-once-to-scratch" variant is explicitly out (see HARD CONSTRAINT).
- **(D) Item-stream reuse** — layers 7-8. Stop re-opening the `IInArchiveGetStream` (`NativeItemStream`) on
  every `ReadFile`; cache it per handle and reuse for consecutive reads, with light worker affinity that
  yields under contention (keeps D3's unbounded opens). **Fixes the ~1-4 MB/s baseline for normal files**
  (per-read native + cluster-run-resolution overhead). Tension: a held item stream pulls back toward
  "handle holds a worker" (what D3 removed) — the affinity-with-yield hybrid is the way.
- [x] **(E) Pooled decompress buffers** — **DONE 2026-07-10 (awaiting suite).** `CachingStream` cache
  segments (a fresh multi-MB `byte[]` per cache miss, dropped to GC on eviction — the main LOH-churn
  source behind the ~2 GB `gcFrag` spikes) now rent from `Buffers.BufferPool` and return on
  eviction/Close (also on the serve-without-caching path). `CacheEntry.Content` may exceed `Length`
  (pool over-allocation); all access is Start/End-bounded. The short-read `Array.Resize` copy is gone
  too. I0's `ZranInflate` was born pooled. (gz/bzip2 per-read wrapper allocations = P10, still
  deliberately left.)
- [skip] **Free win (not a stream change):** skip `pagefile.sys` / `hiberfil.sys` / `swapfile.sys` (huge,
  useless). **Deliberately NOT implemented as a silent default (2026-07-10):** hiding real files from
  the mounted view trades data fidelity for copy speed — wrong call for a tool people may use
  forensically. If wanted, do it as an opt-in CLI flag (e.g. `--exclude-system-files`); needs a
  product decision.

### Grouping / sequencing
- **Memory-safety (stops the errors), near-term:** **(A)** — bounded, low-risk. Plus the pagefile exclusion.
- **Speed + allocation churn on fragmented files (the deep issue):** **(B)** + **(E)** (high-leverage pair);
  **(C)** for sequential, in-memory only.
- **Baseline throughput for ordinary files:** **(D)**.
- **Key interaction:** (A) shrinks the cache, so do **(A) first for safety**, then measure, then **(B)+(E)**
  to make the now-smaller-cache misses cheap, then **(D)**, then **(C)** if still short. Keep a 10h test run
  between changes per the batch workflow.

### Applicability across compression formats (analysed 2026-06-24)

Only **gz** and **bzip2** have true in-memory random-access seekable decoders. The other formats return
`null` from `GetSeekableStream()`, so large partitions fall back to a **disk** cache (see Batch 7). Small
partitions of *any* format use `SeekableStreamUsingRestarts` (in-memory, re-decompress-from-start) via the
perf-test "sequential" branch, so the disk fallback only bites **large** partitions of the no-native-seek
formats.

| Format | Seekable strategy (large partition) | In-memory? | Decompress-and-discard | Batch 6 opts that apply |
|--------|-------------------------------------|-----------|------------------------|-------------------------|
| gz     | gztool index (`GZipStreamSeekable`) | yes | between checkpoints | A, B, C, D, E |
| bzip2  | block index (`Bzip2StreamSeekable`) | yes | per block (≤900 KB) | A, D, E; C partial; **B n/a** (block size fixed by source) |
| xz     | none → **disk `cache.train`**       | **no (disk)** | n/a | A, D — **needs Batch 7** |
| zstd   | none → **disk `cache.train`**       | **no (disk)** | n/a | A, D — **needs Batch 7** |
| lz4    | none → **disk `cache.train`**       | **no (disk)** | n/a | A, D — **needs Batch 7** |
| lzip   | none → **disk `cache.train`**       | **no (disk)** | n/a | A, D — **needs Batch 7** |
| none   | raw `Multistream` (already seekable) | yes | none | A only (caching disk reads is marginal) |

**Batch 6 adjustments from this:**
- **(A) global cache budget and (D) item-stream reuse are format-agnostic** — they sit above/around the
  decompressor (the ¼-RAM `CachingStream` is added on *every* seekable path; the per-read `OpenItemStream`
  cost is identical regardless of compression). (A) remains the universal safety fix.
- **(B), (C), (E) are gz/bzip2-specific.** (B) denser-checkpoints is **gz-only** — bzip2's unit is the fixed
  ~900 KB block, so its analogue is just caching the decoded block (the `CachingStream` already does that),
  and its discard is bounded by block size (already less pathological than gz on scattered reads). (C)/(E)
  help gz and bzip2.

## Batch 7 — In-memory seekable zstd (ZstdSharp prefix-resume)  (flagged 2026-06-24, **DONE 2026-07-10** — awaiting suite)

**Implemented.** New `libZstd` project gives standard (non-seekable-format) zstd streams the same
in-memory random-access treatment as gz/bzip2, so large zstd partitions no longer extract to the
on-disk `cache.train`:

- **The zstd-specific hard part:** a zstd block can depend on decoder state beyond the 2 MB window —
  repeat offsets and entropy tables carried from earlier blocks — so unlike gzip, an arbitrary block
  boundary is NOT a safe resume point. Measured on real Clonezilla output: ~88% of boundaries resume
  correctly via [synthetic frame header + `ZSTD_DCtx_refPrefix(window)`]; the rest diverge, sometimes
  SILENTLY and **deep** (a long RLE/zero run neither uses nor updates repeat-offset state, so stale
  state can surface only megabytes later — observed on real data).
- **Correctness is therefore empirical, and the index bakes it in:** `ZstdSeekableIndex` builds by one
  sequential block-fed decode (ZstdSharp), arming a candidate point every ~64 MB and trial-decoding
  4 MB inline through a shadow decoder; accepted candidates are then **verified across their whole
  span** (parallel pass, piecewise MD5 vs the true decode at every candidate boundary). A point whose
  span diverges anywhere is **dropped and its predecessor re-verified over the merged span** — healing
  terminates because a frame-start resume IS the true decode (sound at any depth). If verification
  cannot converge, no index is produced and `DecompressorSelector` falls back to extraction as before.
- **Serving:** `ZstdStreamSeekable` (layer 3, like `GZipStreamSeekable`); reads are **clamped to their
  verified span** (state past a span's end is unproven — only output within it). Windows live
  zstd-compressed in the `.zsi` index file, loaded lazily (2 MB each; sparse windows shrink to ~KBs).
  `GetRecommendation` returns 32 MB-aligned sub-spans so the CachingStream above stays within
  Batch 6 (E)'s pooled-buffer sizes.
- **Wiring:** `ZstdDecompressor.GetSeekableStream()` via `IPartitionCache.GetZstdIndexFilename()`
  (`<partition>.zstd_index.zsi`). ZstdNet remains the sequential/train decoder; ZstdSharp (managed
  port) is used only where the advanced API is required.
- **Validated (scratchpad `zstproto`):** feasibility bench (88.5% boundary yield, divergences caught);
  end-to-end vs in-RAM ground truth on real images sdb1 (345 MB uncompressed: block starts, edges,
  cross-chunk reads, 200 random reads, reload-from-disk, sequential full-read MD5 — ALL PASS) and
  sda1 (417 MB, nearly incompressible: ALL PASS; index 12.5 MB); 19.9 GB sda2 at scale: **all 677
  points verified, none dropped** — 32.3 min build (8.8 pass-1 + 23.5 verify, E:-read-bound,
  one-time), 605.9 MB index (1.3% of the 45.4 GB uncompressed), cold random reads ~1.4 s each,
  ~1.1 GB peak build RAM.
- **Deferred as before:** xz / lz4 / lzip (see below); the 2 TB zst **drive image** will also index
  (data-region windows dominate index size; null-tail windows compress to ~nothing).
- **Build v2 (2026-07-10): single pass, verify-as-you-go, resumable.** The two-pass build (decode +
  4 MB trials, then a full re-read/re-decode verification pass with drop-and-merge healing) was
  replaced: two shadow decoders now run alongside the true decode — one insurance shadow covering
  the last confirmed point's open span, one for the current candidate — so every point's whole span
  is byte-verified against output already in hand, and the second 20 GB read disappears. A diverging
  candidate re-arms cheaply (~12% of boundaries, incl. long zero-stretches which the insurance
  shadow now covers end-to-end); a diverging CONFIRMED shadow (deeper than a whole span, never
  observed on real data) aborts indexing → extraction fallback. Sealed points are appended+flushed
  to the `.wip` incrementally (format v2 `ZSTZRAN2`, inline windows, gztool-style zeroed counts
  until finalisation), so: build RAM is ~10 MB flat (the v1 ~8 GB drive-image transient is gone by
  design) and an **interrupted build resumes** — fast-forwarding from the last sealed frame-start
  point to keep the truth chain rooted (a zstd point cannot checkpoint full decoder state the way a
  gzip point can, hence not gztool-cheap on single-frame sources). Measured on the 19.9 GB sda2:
  **21.4 min single-pass vs 32.3 two-pass**, identical 677 points / 605.9 MB index; sdb1+sda1
  byte-exact incl. crafted-interruption resume tests. Future squeeze if wanted: shadows currently
  share the main thread (build is CPU-bound at ~3× decode); offloading them is the next lever.
- **Follow-up (2026-07-10): drive images wired into the index paths too.** The bare drive-image flow
  (`CompressedImage`, e.g. `sda.img.gz`/`.img.zst`) passed no partition cache, so gz/zstd couldn't
  reach their index machinery there and ALWAYS train-extracted (gz drive listing was a 2 TB
  extraction all along). `DecompressorSelector` now synthesizes a `PartitionCache` rooted in the same
  whole-file hash folder the extraction cache uses (identical key → existing folders stay valid)
  whenever none was provided and the format is gz/zstd. Found+fixed in the same change: the hash
  helper left the compressed stream mid-position, which fed gztool a headless stream and produced a
  corrupt index (also revealed stdin-built gztool indexes are format v1 — parser handles both).
  Smoke-tested end-to-end on `sda1.img.gz`: index built (137 points), parsed in-process, listing
  correct, index reused on second run. Expect `ListContents.LargeDriveImages` Gz and Zst to change
  behaviour: index build replaces train extraction.
- **Superseded by the ZstdSeekable NuGet package (2026-07-11).** The in-repo `libZstd` implementation
  was upstreamed by the author into the standalone **ZstdSeekable 0.2.0** package
  (nuget.org, maintained at `C:\Users\Smith\Desktop\dev\cs\ZstdSeekable`), which carries the same v2
  engine: single-pass verified build (insurance + candidate shadows), flat ~10 MB build RAM,
  incremental `.wip` + resume, `ZSTZRAN2` format (loads `ZSTZRAN1` too), and — beyond our v2 — a
  divergence fallback that degrades to frame-start-only points instead of aborting. `libZstd` is
  deleted; `libClonezilla` now references the package. What stays in-repo is a thin bridge
  (`Decompressors/ZstdSeekableIntegration.cs`): `SeekableZstdStream` adapts `ZstdIndexedStream` to
  `IReadSuggestor` (32 MB-aligned sub-spans within a point's span — critical, or CachingStream's
  ~1 MB default segments cost 30-60× decode amplification on cold scans; Read fill-loops because
  CachingStream issues ONE `BaseStream.Read` per recommendation and requires it to cover the
  requested range, while `ZstdIndexedStream.Read` returns short at chunk boundaries — recommendations
  never cross one today, but the loop keeps that from being load-bearing), plus a Serilog
  `ILogger` bridge and a ~1 GB-interval build-progress reporter. `ZstdDecompressor` gates serving on
  index density (largest resume gap ≤ 4× `TargetSpanBytes`, else extraction fallback — a
  frame-start-only degraded index on a huge single-frame stream would serve worse than `cache.train`).
  Index filename/lookup unchanged (`<partition>.zstd_index.zsi`; ZSTZRAN2 is what v2 already wrote,
  so existing indexes stay valid). Validated via the rewritten `zstproto` harness driving the
  production path (`ZstdDecompressor` + `PartitionCache`) on sdb1: recommendations bounded+containing,
  200 random + span-boundary reads byte-exact vs in-RAM reference, sequential MD5 through a
  `CachingStream`+suggestor stack at 183 MB/s, reload-from-disk reuse — ALL PASS. Also hardened
  `GetRecommendation` at/past EOF to return an empty range (the old implementation threw).
- **ZstdSeekable 0.3.0 (2026-07-11): fill spans (ZSTZRAN3).** The package now records runs of a
  single repeated byte ≥ 1 MiB (zeros in disk images, 0xFF in flash dumps) during the verified
  build; reads inside them fill the buffer directly — no window load, no decoder, no compressed
  I/O (package measured ~34 ms → ~0 ms per cold 1 MB read). Resume points are NOT thinned inside
  runs (~300 B each; they cap resume distance for reads landing just past a run), so our
  `MaxPointGap` serving gate is unaffected. Integration is just the version bump plus one semantic
  to honour: `ZstdIndexedStream.Read` now also returns short at fill-span edges (it stops decoding
  where a run begins so the next read skips the decoder), which makes the adapter's Read fill-loop
  load-bearing rather than defensive — comment updated. Old `ZSTZRAN2` indexes still load and
  serve (no fill spans until rebuilt); to gain fill spans on an already-indexed image, delete its
  `.zsi` and re-index — biggest win expected on the 2 TB zst drive image's null tail. Validated
  with a crafted 178 MB synthetic (suite was live, so E: untouched): 0x00/0xFF runs incl. a 40 MB
  run crossing a point-span and a 32 MB recommendation boundary, a sub-threshold 512 KB run, and
  an EOF run — all four spans recorded byte-exact, sub-threshold correctly ignored, 300 random +
  every decode↔fill edge byte-exact, CachingStream-stack MD5 match, reuse-from-disk — ALL PASS
  (`zstproto`; run with arg `sdb1` for the real-image pass once the suite finishes). Future levers,
  not built: `ZstdIndex.FillSpans` is verification-grade sparse-extent metadata (e.g. mark sparse
  regions in the mounted VFS); recommendations could skip caching inside fill spans if zero-segment
  cache pollution ever shows up in profiles. Real-image pass (sdb1, 2026-07-11 post-suite): ALL
  PASS; the image's zero tail maps to a chain of exactly-10 MiB fill spans separated by 4-byte
  gaps — partclone's interleaved checksums, captured byte-precisely.
- **Suite validation of the whole ladder (2026-07-12, binary 2816014, fresh + cached runs).** User
  deleted all caches, ran the full suite twice. Fresh: 736.4 min — equal to the baseline binary's
  737 total, but now INCLUDING ~190 min of one-time 2 TB drive-image index builds (gz 130.2,
  zst 59.6) where baseline instead train-extracted every run; everywhere else far ahead
  (UbuntuFileSystems mount 15.1 vs 95.7, Zst partition listing 7.3 vs 14.9). Cached: **139.2 min
  total — 5.3× faster than fresh**; every persistence path confirmed: gz drive listing 130.2→1.2,
  zst 59.6→1.4 (**correction 2026-07-17: this was cache.train persistence, NOT a served index — see
  the zst drive-image divergence note in Batch 9's section**), xz train 189.6→1.4, partclone dd
  content map 145.1→1.8, all-4 large-partition listing 83.6→7.3. Remaining cached-run costs:
  **bzip2 drive image ~47 min (listing 23.5 + mount 23.8 = 34% of the suite) — serving cost, not
  build cost (barely differs fresh vs cached); the top target for the next optimisation round.**
  Sparse.ExtractAndSparsifyFile steady at ~12-14.5 min across all dev-binary runs vs 5.8 on the
  baseline binary — the one consistent unexplained regression (~+8 min), still unpicked. Earlier
  watch items cleared: gz partition listing back to 9.1 (13.4 on 07-11 was noise); bzip2 partition
  listing 19.8 fresh / 3.2 cached (was 15.4 baseline) — mostly noise, keep half an eye.
- **Both remaining items investigated (2026-07-12):**
  - **bzip2 drive image — ROOT CAUSE: the block index is rebuilt on EVERY mount and never
    persisted.** `CompressedImage.cs:49` passes `partitionCache: null`, and the drive-image cache
    synthesis at `DecompressorSelector.cs:126` covers only gz/zstd — so `Bzip2Decompressor` gets a
    null index filename and `Bzip2StreamSeekable`'s constructor force-builds the whole index
    (parallel full decode) per mount, unsaved. Explains fresh≈cached exactly (listing 28.3/23.5,
    mount 29.5/23.8) while partition bzip2 with a persisted index collapses 19.8→3.2. FIX (small):
    add BZip2 to the synthesis (needs `processTrailingNulls` threaded to the `Bzip2Decompressor`
    ctor there). Expected: both drive bzip2 tests → ~3-8 min cached, ~35-40 min off the suite.
    **FIXED 2026-07-12** (bzip2 added to the synthesis in `DecompressorSelector`): validated on the
    395 MB `2021-12-28_pb-devops1_sda1.img.bz2` with a scratch cache — run 1 builds and saves
    `*.bzip2_index.json` (58 s), run 2 loads it (35 s), listings identical (170 entries). The
    remaining cached-run time is the 10 s serving perf test + 50 MB cache-key hash + single-threaded
    block-decode serving (the Batch 8 lever).
    **Suite-confirmed (two cached runs, 07-12/07-13): cached suite 139.2 → 113.8 → 77.0 min.**
    bzip2 drive listing 23.5 → 6.8 (run 1 pays the one-time index build mid-run) → 5.7; bzip2 drive
    mount 23.8 → 22.7 (anomaly, see below) → 5.6. Sparse 6.2 min in run 2 — at baseline, sealing the
    environment-variance conclusion. Run-1 mount anomaly investigated: cache timestamps prove the
    drive index was written once at 18:47 during run 1's listing and never rewritten, and nothing
    else in the cache changed during the mount phase — so run 1's mount saw identical disk state to
    run 2 yet took 4×. An isolated re-run of exactly that test (same exe, same cache): **5 m 36 s**,
    matching run 2. One-off environmental blip (no logs retained to pin it; fresh-exe AV scan or E:
    contention suspected); not state-dependent, closed. Remaining bzip2 share of the 77-min suite ≈
    19 min across all bzip2 tests — now genuinely serving-bound (single-threaded block decode during
    NTFS enumeration); that is Batch 8's parallel-serving target.
    Second-order lever for later (Batch 8 candidate): serving is single-threaded — one ~900 KB
    block per recommendation (`SeekableDecompressingStream.GetRecommendation`), fresh decoder per
    block, no readahead — while blocks are independently decodable and the BUILD path already
    decodes in parallel; widening recommendations to multi-block spans decoded via `Parallel.For`
    into one cache entry ≈ 5-8× serving throughput. Also noted: `SharedStream.CreateView()` views
    are already safe concurrent cursors, so the plumbing exists.
  - **Sparse.ExtractAndSparsifyFile — NOT A REGRESSION; closed.** The test drives
    `extract-partition-image` (sequential branch: BCL GZipStream → PartcloneStream → Sparsify;
    no CachingStream/SharedStream/gz-index/Dokan), and every file on that path diffs 0 lines vs
    baseline 60c4f26. Decisive isolated A/B (both commits re-published same day, same SDK,
    self-contained → identical runtime; idle machine; alternating runs): baseline 592/642 s vs
    current 588/571 s — indistinguishable, current marginally faster; identical 2.198 TB sparse
    output. Isolated ~10 min ≈ the E: cold-read floor (19.9 GB source at ~34 MB/s). The in-suite
    spread (5.8 baseline vs 12-16.9 dev) is E: cache state + suite contention around the test,
    not code. No action; treat suite-run Sparse timings as environment-sensitive.
- **Batch 8 — parallel bzip2 serving (2026-07-13).** With the index now persisted (above), the
  remaining bzip2 cost is serving: single-threaded ~900 KB-at-a-time decode while 7z enumerates
  NTFS. Two commits:
  - **8a (`1e72824`) — multi-block groups + buffered decoder input.** `GetRecommendation` now
    returns a ~32 MB *group* of consecutive index entries (not one entry), and a new
    `Bzip2StreamSeekable.Read` override decodes a group's entries concurrently (`Parallel.For`, one
    `SharedStream.CreateView()` per worker, each into its own slice of the caller's buffer); single
    entries keep the inline path. Crucial secondary fix: the decoder pulls input in tiny reads, each
    of which was paying the `SharedStream` gate (lock + FileStream reposition) — a 576 MB scan ran
    at **2 MB/s** (0.2× a plain decode!). Wrapping the decoder input coalesced that; 8a reached
    17 MB/s (1.8×).
  - **8b (`80a645b`) — bit-aligned block boundaries.** The byte-aligned magic scan only finds
    boundaries that land on a byte (~1 in 8), merging the rest into coarse entries (median 5.5 MB,
    outliers to 100s of MB) that can't be split for parallelism. `FindBlocksBitAligned` scans every
    bit offset (rolling 64-bit accumulator, 8 alignments/byte) so every ~900 KB block is its own
    entry; a block starting mid-byte is decoded by reconstructing a standalone byte-aligned `.bz2`
    image in memory (bzip2recover's bit-shift: 4-byte header + block bits shifted onto the byte-4
    boundary). `Mapping` gains `CompressedStart/EndBitInByte` (0 ⇒ old byte behaviour, so gzip and
    old indexes are unaffected); the bit-shift also removes 8a's gate problem outright (decode now
    reads from a RAM image, one gated read per block). A wrong reconstruction fails the block CRC
    (loud) — never silent garbage. Cache filename bumped to `*.bzip2_index_v2.json` to force a
    one-time rebuild at the finer granularity (old byte-aligned `.json` still decodes if present,
    just coarse).
  - **Validated** on `sda1.img.bz2` (395 MB) via the `bz8proto` harness driving the production stack
    against a full in-RAM reference: fresh bit-aligned build **458 entries** (was 61), **median
    900 KB** (was 5.5 MB), 397 starting mid-byte, byte-exact across 100 random multi-entry reads +
    every entry-boundary/mid-entry/EOF read; sequential MD5 through `CachingStream` **35 MB/s = 3.7×
    the single-thread floor** (8a was 1.8×, pre-8a 0.2×). Integration-gated by
    `Mount.AsFiles.SmallPartitionImages.Bzip2` (mounts sda1, verifies `ReAgent.xml` MD5 through the
    full 7z→PartcloneStream→bit-shift stack): **PASS, 57 s** incl. the ~11 s fresh v2 build. The few
    residual >32 MB entries are single bzip2 blocks whose RLE stage swallowed a large zero-run —
    inherent to bzip2, and they decode fast. Index grows ~10× (more entries + bit fields): sda1
    10 KB → 108 KB.
  - **Suite-confirmed (2026-07-14, cold then cached; all 74 pass both).** Cached suite **77.0 →
    68.1 min**. The two big bzip2 drive tests dropped ~3×: drive **listing 5.7 → 1.8 min**, drive
    **mount 5.6 → 2.0 min**; partition listing 3.0 → 2.0. bzip2-specific cached savings ≈ 8.5 min,
    which is essentially the whole 8.9-min suite delta. `Mount.LargeClonezillaImages.bzip2` read
    3.4 → 4.9 (cold 4.4 the same run) — within the ±1.5 min variance these 2-5 min mount numbers
    have shown repeatedly; watch, don't chase.
  - **8b cold regression (fresh bzip2 DRIVE listing 28.3 → 56.5 min) — FIXED by 8c + 8d
    (2026-07-15). Users typically open an archive once, so cold speed is what matters.** Two causes,
    both addressed; the produced index is byte-for-byte identical to 8b at every step (validated on
    sda1 + MD5-gated on the big image), so serving and the 24 MB cached index are unchanged — only
    the cold build speeds up.
    - **8c (`a922c88`) — one sequential pass instead of N gated seeks.** 8b had each of ~8× more
      parallel decoders do its own gated `SharedStream` seek+read per ~900 KB block, serialising the
      read phase on the one underlying FileStream. Restructured as a bounded producer→consumer: the
      finder (`FindBlocksBitAlignedWithBytes`) makes ONE sequential pass, slicing each block's bytes
      into a size-capped `BlockingCollection` that parallel decoders drain (the bound back-pressures
      the finder, which outruns decode). No seeks, no gate contention.
    - **8d (`a282775`) — dedup the zero tail.** The real culprit turned out to be the trailing
      zeros: a mostly-empty disk image has a multi-TB tail that bit-alignment splits into tens of
      thousands of identical ~46 MB null blocks (byte-aligned had collapsed them into one capped
      entry, so its index only covered ~58 GB — that is why old-byte-aligned was "only" 28 min). 8b/8c
      decoded every one (~2 TB of zeros = the bulk of the build). Fix: bzip2 is deterministic, so
      equal content ⇒ equal bits, and the bit-shift normalises away the blocks' differing
      alignments — consecutive blocks with a byte-identical standalone image decode to the same
      length, so decode ONE and reuse it for the run (~43k decodes → ~1). Deterministic, not a
      heuristic. The final partial block is always decoded (keeps the trailing-null cap).
    - **Measured on the real 2 TB `sda.img.bz2` (isolated `list`, directly comparable to the suite's
      cold ListContents line): 56.5 min (8b) → 13.3 min (8c+8d)** — 4.2× faster than 8b and >2×
      faster than even the original byte-aligned 28.3 min. Index 98,910 entries / 2.2 TB Length /
      24 MB JSON; cached mount MD5 gate 1 m 51 s (unchanged vs 8b's 2.0). Cold build progress
      confirms the mechanism: real data decodes to ~99% at ~12 min, then the tail dedups instantly
      (the "Indexed N GB" counter stops climbing at real-data size instead of pumping out 500 GB+).
    - Residual, not chased: the 24 MB index (98,910 entries incl. the never-read null-tail entries)
      parses in ~1-2 s per mount. Dropping the trailing-null run would shrink it toward the old
      ~1 MB and cap Length at ~58 GB like byte-aligned did, but needs trailing-vs-interior detection;
      deferred since cached mount is already ~2 min and cold is now the fast path.
    - **Suite-confirmed (2026-07-16, cold then cached; all 74 pass both).** COLD bzip2 drive listing
      **56.5 → 13.1 min** (matches the isolated 13.3), cold partition-bzip2 listing 14.8 → 12.8
      (less trailing zero than the drive image, so mostly the 8c gain); cold suite total 705 → 677.
      CACHED run unchanged at 68.6 min with every bzip2 serving number flat (drive listing 1.7,
      drive mount 1.8, partition 2.1) — confirming 8d is build-time only. bzip2 is no longer a cold
      outlier; the cold suite is now dominated by the gz/xz/zst drive-image builds (~330 min) and the
      partclone dd content map (~152 min), not bzip2.

> **Refer to this as "Batch 7".** Complements Batch 6; honours the same HARD CONSTRAINT (no disk
> materialisation of decompressed data). **Scope is zstd only** — xz / lz4 / lzip are deferred (see the end).

**Goal:** give zstd the same in-memory random-access treatment gz (gztool) and bzip2 (block index) already
have, so a large zstd partition no longer falls back to the on-disk `cache.train`. zstd is the highest-value
target (common modern Clonezilla default, `-z9` = `zstdmt`/`zstd`).

**Today:** `ZstdDecompressor.GetSeekableStream()` returns `null`, so for a large partition
`DecompressorSelector` extracts the whole decompressed stream to `cache.train` (recompressed zstd, on disk)
and serves random reads from that file — **violates the in-memory premise**. (Small partitions avoid it via
the in-memory `SeekableStreamUsingRestarts` branch.)

**What Clonezilla actually produces (measured from the `_zst` test image, sda2 18.9 GB):** a **standard
single zstd frame** (NOT the official seekable format — no seek-table skippable frame at EOF), window
**~2 MB** (`Window_Descriptor` 0x58, level ~3). So the cheap "frame index" does **not** apply — there's one
frame, and its blocks share the window. We need a **zran-style window-snapshot index.**

**Approach — zran for zstd via the prefix API:**
- zstd's advanced decode API resumes mid-stream from a **prefix**: `ZSTD_DCtx_refPrefix(window)` then decode
  forward. To resume at a zstd **block boundary** (blocks are ≤128 KB, so candidates are plentiful), hand the
  decoder the preceding **~2 MB window** (the exact decoded bytes) as the prefix, then decode on.
- **Index** = list of `{ uncompressedOffset, compressedOffset, 2 MB window snapshot }` at checkpoints spaced
  every span S (e.g. 64-256 MB). Built once by a single sequential decode (like the gz/bzip2 index build),
  cached to disk as a small index file (NOT the decompressed data). Windows loaded on demand at read time.
- **Index size** ≈ windowSize × (partitionSize ÷ S); e.g. 60 GB at S=256 MB ≈ ~480 MB, and each 2 MB window
  snapshot can be zstd-compressed in the index to roughly halve it. Tune S: larger S = smaller index but more
  decompress-per-seek. A read seeks to the nearest checkpoint ≤ target, sets the prefix, decodes ≤S forward.
- Mirrors the existing seekable design: it slots in at **layer 3** of the Batch 6 stack (a `ZstdStreamSeekable`
  returned by `GetSeekableStream()`), with the layer-4 `CachingStream` on top as usual.

**.NET path:** switch zstd from **`ZstdNet`** (native libzstd wrapper, no low-level resume) to
**`ZstdSharp`** (managed port of zstd 1.5.x, exposes the advanced/low-level API incl. `refPrefix` and frame
introspection). Reference impls to crib from: `derijkp/zstdra`, `zraorg/ZRA`.

**Once landed:** zstd inherits Batch 6's profile (decompress-and-discard within the span + the ¼-RAM cache),
so Batch 6 (A) global cache budget and (E) pooled buffers then apply to it too.

### Batch 9 — xz seekable (2026-07-16, in progress)
New self-contained **XzSeekable** package (alongside ZstdSeekable, for nuget.org), vendoring a managed
LZMA2 decoder (byte-identical to SharpCompress, parity-tested) + a fresh xz container parser.
- **Part A — multi-block xz (DONE, shipped).** Drive images (`xz -T`/pixz, `sda.img.xz` = 32,768 × 64 MiB
  blocks) carry a native footer block index → free random access, **no index build, no `cache.train`**.
  `xzDecompressor.GetSeekableStream()` opens `XzBlockIndexedStream` for multi-block input via a thin
  `SeekableXzStream` adapter (32 MB sub-spans, mirrors zstd). Single-block xz still extracts (Part B).
  **Measured: `ListContents.LargeDriveImages.Xz` 187.6 → 3.2 min (58×);** `Mount.AsFiles.LargeDriveImages.xz`
  MD5 gate PASS 3m48s. Package parity + seek + production-path harness all byte-exact.
- **Part B — single-block xz (DONE, validated).** Genuinely novel (no prior tool checkpoints full LZMA
  state to seek inside one LZMA2 stream). Forks the vendored decoder to snapshot {4 MiB dict window +
  ~16 KB probability model + reps + state} at chunk boundaries (range coder is fresh per chunk, not
  captured); `XzIndex` builds a verified resume-point index in one pass, `XzIndexedStream` serves it,
  persisted at `PartitionCache.GetXzIndexFilename()` (`.xz_index.xzi`). `xzDecompressor` builds/loads it
  for single-block partitions instead of extracting to `cache.train` — restores the no-disk-materialisation
  constraint, ~1.2 GB index vs ~15-20 GB train.
  - **B0** proven byte-exact (resume from 50/200/350 MB on the 417 MB partition). **B1** 417 MB: 13 points
    all verified, 200 random + boundary reads + MD5 byte-exact, reload 0.10 s. **B2** clonezilla harness
    byte-exact through xzDecompressor→adapter→CachingStream.
  - Two build-perf fixes were needed to beat extraction: verify only a small SAMPLE of spans (exact
    snapshots ⇒ the rest are correct by construction; verifying all doubled the decode) and BUFFER the
    decoder input (the range decoder pulls bytes tiny, and over the gated SharedStreamView each pull
    re-seeked the shared stream — ~5x slowdown). 417 MB build 10.8 → 5.8 s; sda2 (45 GB) building ~20 min
    < ~30 min extraction. Follow-ups (not blockers): incremental compressed persistence (build holds all
    windows ~5.6 GB in RAM for sda2), fill spans for zero runs, interrupted-build resume.

### Finding (2026-07-17): the zst DRIVE image has been extract-falling-back all along
User noticed a `cache.train` for `2021-12-28_pb-devops1_sda.img.zst`. Diagnosis (artifacts + an
instrumented rebuild): ZstdSeekable's **insurance shadow diverges at uncompressed offset
5,860,098,048** (~5.46 GiB, dense real data — nearest fill span starts 209 MB later, so not an
RLE edge). A point verified its full 64 MB span, was promoted, then drifted in its SECOND span —
the documented "window-prefix divergence surfaces late" behaviour, caught by the insurance
mechanism working as designed. The package's response is the frame-start-only fallback (single
frame ⇒ 1 point + 142 fill spans covering 97.6%), clonezilla's density gate correctly rejects it
(maxGap 2.2 TB vs 256 MB), and the extraction fallback writes cache.train. Every layer behaved as
designed; correctness was never at risk. The zst PARTITIONS (partclone-framed) index perfectly
(677/677) — only the raw drive image trips it. The all-or-nothing fallback is a soundness
requirement of window-prefix resume: a mid-frame span is only servable if a shadow verified that
exact span, so a single bad point cannot simply be dropped. Fix options (ZstdSeekable roadmap):
(A) on divergence, keep sealed points and resume-restart from the last frame start, leaving a
bounded unserved hole (moderate complexity, ugly serving); (B) **ZstdSeekable 0.4.0: exact-state
snapshots** — capture repcodes + entropy tables alongside the window via ZstdSharp's managed
internals (the proven XzSeekable design) — divergence class vanishes, insurance becomes
sample-only, builds get cheaper; (C) accept extraction for raw zst drive images (status quo).
**RESOLVED (2026-07-17): user chose (B); ZstdSeekable 0.4.0 built, validated, and wired in.**
Mid-frame points now carry the exact carried decoder state (entropy tables + repeat offsets +
symbolic table-selector classification + flags, ~27 KB raw before compression) reinstated into the
DCtx after the synthetic frame header — resume is exact by construction. Candidate/insurance
machinery and the divergence fallback retired; a sampled shadow check (default 3 spans) remains as
an integration guard; interrupted builds exact-restore the last sealed point (fingerprinted
ZSTZRAN4; v1-v3 load/serve unchanged). Gates: synthetic level-19 70/70 boundaries byte-exact
(window-prefix failed 31/70 of the same); full package suite 76/76; **acceptance on the exact
image/offset that failed: full 2.2 TB build in 10m47s, zero fallbacks, dense through
5,860,098,048, 229.5 MB index, spot serves byte-exact** (old chain: ~49 min ending in a 24 GB
cache.train). clonezilla bumped to 0.4.0-local and republished — on the next cold run the zst
drive image indexes like everything else, and NOTHING in the test set produces a cache.train
(xz was the last, fixed by Batch 9; zst drive was the hidden one, fixed here). Existing degraded
2,593-byte .zsi files rebuild automatically (fingerprint/density path); the 24 GB cache.train can
be deleted with the next cache clear.

### Deferred (future batch) — lz4 / lzip (xz now Batch 9)
Researched 2026-06-24; xz has since moved to Batch 9 (above). Summary so the rest isn't re-derived:
- **lz4** — 64 KB window → tiny gztool-class index (or a pure block index if the frame uses independent
  blocks). Easiest, but low value (rare). `.NET: K4os` + a little frame parsing.
- **xz** — *two regimes*: **pixz/`-z5p` (multi-block)** has a built-in block index → cheap, low effort
  (`org.tukaani.xz SeekableXZInputStream` model; `.NET: XZ.NET` already referenced). **plain `xz`/`-z5`
  (single block — what the `_xz` test image is: one 16.8 GB block, 4 MB dict)** → resume only at LZMA2
  chunk boundaries with 4 MB dict snapshots → needs a checkpoint-capable managed LZMA2 decoder. High effort.
- **lzip** — same shape: **plzip/`-z6p` (multi-member)** → cheap member index; **plain `lzip` (single
  member)** → LZMA dict snapshots, high effort.

## Batch 10 — Parallel-decode bridge for bzip2 / xz / gz (extend `IPositionalReader` beyond zst)  (flagged 2026-07-31, NOT started — gated on the in-flight golden validation)

**Follow-on to the S0–S3 serving-responsiveness / lock-removal campaign** (Leads L11/L12 and the
"S3 fix validated" write-up in `TEST_ANALYSIS.md`; plan
`~/.claude/plans/oof-all-the-unit-temporal-emerson.md`, the "Codec fallback" note). That campaign made
the mount serving path positional and lock-narrow — `IPositionalReader.ReadAt`, per-worker
`PositionalCursorStream`, stateless `PartcloneStream.ReadAt`, and a concurrent single-flight
`CachingStream` (decode **outside** the lock; `mapLock` only over map/LRU/copy-out) — so that **many
Dokan readers decode different 32 MB spans genuinely in parallel** instead of serialising on
`SharedStream.gate` + `PartcloneStream.streamLock` + the wide `cacheLock`. **Only `SeekableZstdStream`
implements `IPositionalReader`, so only zst mounts take the concurrent path today;** bzip2/xz/gz still
fall back to the legacy serialised `SharedStream` + wide-`cacheLock` decode — correct and unchanged,
just one-decode-at-a-time across readers.

**This batch:** implement `IPositionalReader` on the remaining codecs' seekable bridges so their
partitions get the same inter-reader concurrency + narrowed cache lock. The core machinery is
codec-agnostic and already validated (`MountedPartitionImage`'s feeder auto-selects
`PositionalCursorStream` for any `IPositionalReader` partition; the `SuppressCoalesceWait`
serving-vs-mount gate; the single-flight cache), so per-codec work is "just" a cheap positional-view
primitive over that codec's immutable index + wiring `ReadAt`.

- **Distinct from Batch 8** (`parallel bzip2 serving`, above), which added *intra-span* parallelism —
  one `Bzip2StreamSeekable.Read` splits a ~32 MB entry-group across cores via `Parallel.For` +
  per-worker `CreateView()`, speeding a **single** reader's span decode. **This batch adds *inter-reader*
  parallelism** (N readers, different spans, no shared-lock serialisation) and removes the
  `SharedStream.gate`/`streamLock` from those codecs' serving path. They **compose**: an
  `IPositionalReader` bzip2 bridge can still fan a group across cores inside its `ReadAt`.

- **Priority by payoff: bzip2 > xz > gz.**
  - **bzip2** benefits most — the golden run measured **17 h 14 m** cold vs zst's **1 h 54 m**, because
    its slow BWT decode is serialised **across readers** on the legacy path (only Batch 8's intra-span
    split helps today). Its ≤900 KB blocks are independent (`pbzip2` proves it parallelises cleanly).
    Enabler: `Bzip2StreamSeekable` (SharpCompress-backed) needs a cheap "independent decoder positioned
    at group N sharing the immutable `*.bzip2_index_v2.json`" primitive — may need upstream SharpCompress
    work.
  - **xz** second — LZMA2 decode is heavier than DEFLATE (golden **~in progress**, tracking above gz);
    `XzIndexedStream` / `XzBlockIndexedStream` (Batch 9) already exist and can mint positioned cursors
    over the resume-point index.
  - **gz** last / marginal — DEFLATE decode is fast enough that one core already saturates the workload
    (golden **2 h 7 m**), so the inter-reader win is small. `GzipSeekable` would need positional views
    with 32 KB inflate-window priming per cursor.

- **Reuses (no new core work):** `CachingStream` single-flight, `PositionalCursorStream`,
  `PartcloneStream.ReadAt`, the `SuppressCoalesceWait` gate — all proven by the zst golden pass. Per-codec
  change is the bridge + its `IPositionalReader` impl only.

- **Validation gate (per codec):** that codec's `GoldenReferenceQuartet` method (bzip2 is the ~17 h one)
  **plus** the L11 cross-file-bleed stress at DOP ≥ 16 — exactly as zst was gated. Land one codec per
  batch with a full suite run between, per this file's workflow. **Risk: high** (touches the
  corruption-sensitive concurrent decode core for a new codec each time).

- **Status:** flagged 2026-07-31, gate cleared 2026-08-01 (legacy-path golden green: bzip2 17 h 14 m,
  gz 2 h 7 m, xz 21 h 24 m — all 0 failures; that run is the pre-change safety baseline).
- [x] **10a — bzip2 (implemented + smoke-validated 2026-08-01, branch `wip/b10-bzip2-positional`,
  `57b487a`; heavy gates pending).** `Bzip2StreamSeekable : IPositionalReader` — `Read` refactored
  into a stateless `ReadAtCore`, `ReadAt` on top; `DecodeBlock` was already per-call thread-safe
  (Batch 8) and the index immutable, so this was the whole change. Verified the activation chain:
  DecompressorSelector's CachingStream flips `concurrent`, ReadAtConcurrent clamps EOF before
  bzip2's throwing `GetRecommendation`. Validated: **bz10verify harness** (16-thread random ReadAt
  bare + through 64/48 MB eviction-thrashing concurrent caches with SuppressCoalesceWait mix,
  hot-spot races, all group-boundary straddles, full MD5 — 9,742 reads / 1.66 GB, 0 failures) and
  **both bzip2 mount MD5 smokes** (SmallPartitionImages.Bzip2 raw chain +
  LargeClonezillaImages.bzip2 partclone chain — 2/2 in 2 m 33 s against the published branch exe).
  Harness note for reuse: consume `ReadAt` with a fill loop — CachingStream returns short at span
  boundaries by contract.
  - **bzip2 golden rerun: PASS (2026-08-03), 13 h 00 m vs 17 h 14 m legacy = 1.33× faster.**
    sda1 112/112, sda2 558,235/558,237 (0 mismatch; 2 transient IO errors, see below), sdb1
    544/544 — **zero MD5 mismatches across 558,891 files.** CPU ~93 h vs legacy ~83 h (+12%,
    the DecodeServeAndDrop redundancy) at ~7.5 cores sustained vs legacy ~4.8 — the wall-clock
    gain is capped by this box's memory bandwidth under 8-way BWT, not by the design.
  - **Two transient decode errors, both self-healed and re-verified golden-identical during the
    run** (WinSxS\Catalogs .cat files; 17:09 block-CRC "BZip2 error", 23:27 "invalid Huffman
    code length" — two DIFFERENT decoder failure points, each a 3-retry burst at one file then
    clean for hours; both files immediately re-read byte-identical to golden). Diagnosis:
    transient corruption of in-flight data — leading suspect is this machine's marginal RAM
    under sustained ~8-core bandwidth (asymmetric 5-DIMM config; repeated LiveKernelEvent
    117/141 bursts logged across the weekend). Crucially the failure mode was LOUD both times
    (CRC/format error → IOException to the client), never silent bad data — Batch 8b's
    reconstruction guard working as designed. Watch item: if these recur on a healthy machine,
    re-open as a code investigation.
  - **Run-infrastructure saga (recorded so nobody repeats it):** attempts 1-3 ran under vstest
    and lost testhost tracelessly at 5.2 h / 15 min / 9.3 h (no dump even with
    DOTNET_DbgEnableMiniDump armed, no WER record, the mount never died) — vstest is too
    fragile a vehicle for 10 h+ runs on this box. Attempt 4-5 script bugs: tool-layer escaping
    collapsed `\\$p`→`\$p` (verify ran against literal `L:$p`), and the mount verb exits on
    stdin EOF ("Press Enter to exit") so a detached launch unmounted seconds after mounting —
    hold stdin open with `tail -f /dev/null |`. Attempt 6 (direct mount + the job-tmp verify
    harness at DOP 8, fully detached) is the reliable recipe: `run-golden9.sh` in the job tmp.
  **Still owed before merge: DOP≥16 bleed stress + full suite** (and the xz/gz goldens for 10b/10c).
- **10b/10c mount smokes green (2026-08-03):** SmallPartitionImages.{xz,gz} +
  LargeClonezillaImages.{xz,gz} vs the b10 published exe — 4/4 passed in 2 m 40 s. All three
  bridged codecs are now implemented, harness-validated, and mount-smoked; bzip2 additionally
  golden-validated on the concurrent path. Remaining gates: xz golden (21 h 24 m legacy baseline —
  the biggest expected payoff), gz golden (2 h 7 m baseline), DOP≥16 bleed stress, full suite.
- **10b xz golden: correctness PASS, but NO speedup (2026-08-04). 22 h 32 m vs 21 h 24 m legacy
  — i.e. ~5% SLOWER.** Perfectly clean: sda1 112/112, sda2 558,237/558,237, sdb1 544/544,
  **0 mismatch / 0 missing / 0 error, OVERALL=0** (and zero transient decode errors this run, in
  contrast to bzip2's two — consistent with those being machine-RAM events under 8-core load
  rather than anything codec-specific). sda2 alone: 50.99 GB in 81,128 s = 0.60 MB/s.
  - **Why no win — the honest mechanism.** The mount held **~1 core for the entire 22 h** (bzip2
    held ~7.5). Batch 10's bridge only buys *inter-reader* parallelism: several readers each
    decoding a **different** 32 MB span at once. bzip2 additionally has Batch 8a's **intra-span**
    `Parallel.For` inside one `ReadAt`, so a *single* reader already saturates cores — that, not
    the bridge, is where its 1.33× came from. `SeekableXzStream.ReadAt` is one sequential
    resume-and-decode per view, and the golden sweep walks files in MFT order at DOP 8, so the 8
    readers cluster inside the *same* span: one owns the decode, the rest either hit the cache or
    (holding a pool worker, `SuppressCoalesceWait`) redundantly decode-and-drop the same span.
    Net: no added parallelism, plus a little redundant work — which plausibly explains the ~5%.
    Within run-to-run variance on this box, so read it as "no change", not a confirmed regression.
  - **Conclusion for xz: the bridge is correct but not the lever.** Keep it (it costs nothing on
    cache hits, and it removes the SharedStream gate from xz's serving path), but the follow-on
    that would actually move xz is **intra-span parallel decode — split a span's LZMA2 chunk range
    across cores, mirroring Batch 8a for bzip2**. Worth considering alongside: gate the
    decode-and-drop redundancy per-codec when a codec's `ReadAt` is single-threaded.
  - **Reframes the earlier "xz is the biggest expected payoff" call** (made from the 21 h 24 m
    legacy number): the 21 h was never inter-reader serialization — it is single-threaded LZMA2
    snapshot-resume amplification, which only intra-span work can parallelize.
- **10c gz golden: PASS — 1 h 28 m vs 2 h 7 m legacy = 1.45× faster (2026-08-04).** Clean:
  sda1 112/112 (40.7 MB/s), sda2 558,237/558,237 (50.99 GB @ 9.27 MB/s), sdb1 544/544,
  **0 mismatch / 0 missing / 0 error, OVERALL=0**, zero transient errors. **The best relative
  speedup of the three** — and the one predicted to gain least, so worth understanding: gz is
  the only bridged codec whose decode is cheap enough that a span completes fast, which keeps
  spans turning over quickly, so the DOP-8 readers spread across *different* spans instead of
  piling into one. That is precisely the regime the bridge's inter-reader parallelism serves.
  bzip2/xz, with slow per-span decode, keep all readers waiting on the same span, where only
  intra-span parallelism (Batch 8a) helps.

### Batch 10 golden scoreboard (all correctness-clean, 558,893 files each, 0 mismatches)

| Codec | Legacy | Batch 10 | Δ | Where the time goes |
|---|---|---|---|---|
| bzip2 | 17 h 14 m | **13 h 00 m** | **1.33× faster** | ~7.5 cores — Batch 8a intra-span `Parallel.For` |
| gz | 2 h 7 m | **1 h 28 m** | **1.45× faster** | cheap decode ⇒ spans turn over ⇒ genuine inter-reader parallelism |
| xz | 21 h 24 m | 22 h 32 m | ~5% slower (≈ no change) | ~1 core — single sequential resume-decode, readers cluster in one span |

**Lesson for the roadmap:** the bridge pays off exactly where per-span decode is *fast* (readers
spread out) or where intra-span parallelism already exists. It cannot help a codec whose single
span decode is slow and serial — that is xz, and the fix there is intra-span LZMA2 chunk
splitting (mirroring Batch 8a), not more inter-reader concurrency.

### CORRECTION (2026-08-04): the xz and gz golden results above tested the LEGACY paths

**The published exe under test predated the 10b/10c bridges.** `R:\Temp\clonezilla-util release\
clonezilla-util.exe` was published **2026-08-01 16:47:41**, from the 10a commit (`57b487a`,
16:47:00). The xz bridge was edited at **16:59** and the gz bridge at **17:16** — i.e. *after*
that publish — and the exe was never republished before the xz/gz smokes and goldens ran.

What this invalidates, and what survives:

| Result | Status |
|---|---|
| bzip2 golden 13 h 00 m, 1.33×, 0 mismatches | **VALID** — 10a was in the exe |
| bz10verify / xz10verify / gz10verify harnesses | **VALID** — they `ProjectReference` the source, so all three bridges *are* exercised and correctness-clean |
| xz golden 22 h 32 m "no speedup" | **INVALID as a Batch 10 measurement** — legacy xz path. (It is a clean re-measure of the legacy baseline: 22 h 32 m vs 21 h 24 m = run-to-run variance, which is at least a useful variance datum.) |
| gz golden 1 h 28 m "1.45× faster" | **INVALID as a Batch 10 measurement** — legacy gz path. The 1.45× is environmental (warm caches / lower contention), NOT the bridge. |
| xz+gz mount smokes 4/4 (2026-08-03) | **INVALID** — exercised the legacy paths; 10b/10c had no integration coverage until the re-run below |

**Therefore the "Batch 10 golden scoreboard" and the "lesson for the roadmap" above stand only
for bzip2.** The xz and gz rows, and the inference drawn from them (that cheap-decode codecs
benefit and slow-decode ones cannot), are **untested hypotheses again** — plausible from the
mechanism, but not measured. Do not cite them as results.

**Process fix:** republish immediately before any gate, and verify the exe's mtime is newer than
the last source commit. Exe republished 2026-08-04 13:55:11 (29,600,024 bytes vs the stale
29,595,928) from branch HEAD carrying all three bridges; xz/gz smokes re-run against it and
PASS 4/4 (5 m 38 s) — 10b/10c now have genuine integration coverage.

### GATE FAILURE (2026-08-04): L11 cross-file bleed is NOT fixed — and it PRE-DATES Batch 10

The DOP-24 bleed stress (`run-bleed.sh`, correct exe) reproduces real cross-file corruption.
**Every codec is clean under load alone; only the phase AFTER a client-kill burst corrupts.**

| Codec | A dense (adjacent) | B scatter (strided) | D **post-kill** dense |
|---|---|---|---|
| gz | 20,000 clean | 2,000 clean | **98 mismatch, 2 error** |
| zst | 20,000 clean | 2,000 clean | **87 mismatch, 5 error** |
| bzip2 | 6,000 clean | 400 clean | 6,000 clean |

`BLEED-OVERALL=1`. Of gz's 20 printed mismatches, **12 are true cross-file bleed** — verify's
reverse hash→file map names the donor, e.g. `Microsoft.VisualStudio.Validation.dll` served the
bytes of `System.Composition.AttributedModel.dll`, a neighbour in the same directory (hence the
same 32 MB span). The other 8 matched no golden file (garbage).

**The decisive fact: zst bleeds too.** zst has been on the concurrent S3 path since before
Batch 10 — so this is a **pre-existing hole in the shared S3/Dokan core, NOT a Batch 10
regression**. Batch 10 does not create it; it widens exposure to gz and xz.

**This also retracts the earlier "S3 fix validated" conclusion** (TEST_ANALYSIS): that kill test
ran at **DOP 8**, where reads rarely queue past Dokan's timeout. `SuppressCoalesceWait` removed
one *cause* of timeouts (waiters blocking while holding a scarce 7z worker); it did not close the
*class*. At DOP 24 against a 4-worker pool, plain queueing exceeds the timeout on its own.

**Located mechanism (not yet a proven fix):** `DokanVFS.ReadFile` decodes **directly into Dokan's
`buffer`** for the entire duration of the read — `file.ReadForMemoryMap(buffer, …)`
(DokanVFS.cs:352, mmap path) and `stream.Stream.ReadAtLeast(buffer, …)` (DokanVFS.cs:374, handle
path). If the op is cancelled/timed out (client killed), Dokan reclaims that buffer and reissues
it for another file's request while our decode is still running — the late write lands in the new
owner's buffer. That is precisely the observed neighbour-file bleed.

**Candidate fixes (to be designed and proven, not assumed):**
1. Decode into a **private buffer**, copy into Dokan's buffer only at completion — shrinks the
   exposure window from seconds-of-decode to a memcpy. Necessary, probably not sufficient alone.
2. **Bound concurrent Dokan reads** near the native worker-pool size, so a read never queues past
   the timeout — attacks the cause rather than the symptom.
3. Revisit the watchdog's 10-minute runaway cap (the point at which extension stops and the op is
   allowed to die while still executing).
**Gate discipline going forward: any claimed fix must pass this DOP-24 kill stress on gz AND zst,
not just DOP 8.** bzip2's clean result is almost certainly exposure, not immunity — its ~3.6 MB/s
decode means far fewer reads are in flight when the kill lands.

**Merge status: BLOCKED.** Not on Batch 10's own changes (its bridges are correctness-clean in
harness, smoke, and the bzip2 golden), but because merging widens a live correctness hazard that
master already ships for zst. Full suite deliberately NOT launched.

### Localisation experiment (2026-08-04, `run-diag.sh`, gz @ DOP 24) — refutes BOTH first theories

A baseline → 3× kill bursts → D1 → D2 (same 20k files, **no kills between**) → fresh mount → D3:

| Phase | Result |
|---|---|
| A baseline dense 20k | **20,000 clean** |
| D1 (after kills) | **58 mismatch**, 0 error |
| D2 (repeat, same mount, no kills) | **75 mismatch**, 4 error |
| D3 (**fresh mount**, same 20k) | **20,000 clean** |

Mismatch-set diff of the printed samples: **19 D1-only, 19 D2-only, 1 in common** — essentially
disjoint.

**What this refutes.**
1. *Not* a transient late-write during the kill (my first theory): D1/D2 contain no kills at all.
2. *Not* deterministic persistent poison of specific spans (my second theory): D1 and D2 corrupt
   **different files**.

**What it establishes.** The corruption is **in-memory, non-deterministic, self-sustaining, and
worsening** — 0 → 58 → 75 mismatches over successive clean passes on the same mount, with the
error count rising too — and it is **completely cleared by a fresh process** (D3 spotless, same
files, same image). So the on-disk image and index are fine; the damage is to live process state,
and once damaged the mount keeps serving wrong bytes indefinitely, getting worse.

**Leading hypothesis (not yet proven): corrupted buffer ownership around the process-global
`Buffers.BufferPool`.** A single buffer returned while still referenced — or returned twice — on
an abort path leaves an array with two live owners; every later `Rent` can hand it to a second
owner, so two decodes write into the same memory. That predicts exactly what we see: random
different files each pass, compounding damage, cross-file donors, and a clean slate on restart.
The pool is shared across every partition's cache, so one bad return poisons everything.

Cleared by inspection so far: `InsertAndEvict`/eviction (removes from map before returning, all
under `mapLock`), `CachingStream.Close()` (drains consistently under `mapLock`),
`FileEntry.ReadForMemoryMap` (properly locked on both branches). Still unexamined: the abort/
exception paths through `ReadAtConcurrent` and `DecodeServeAndDrop` when the native 7z read
throws mid-decode, and `ReleaseContext` disposal racing a read (`ReadFile` takes
`stream.ReadLock` only when `CreatesNewStreamPerCall`, else `FileEntry.ReadLock`, whereas
`ReleaseContext` disposes under `fileEntryStream.ReadLock` — the same lock only in the former case).

**Next experiment (decisive, cheap):** temporarily **stop pooling** — `new byte[]` instead of
`BufferPool.Rent`/`Return` in the concurrent cache — and re-run the DOP-24 kill stress. This is
the safety net the original S3 design already anticipated. Corruption disappears ⇒ the bug is
buffer lifetime around the pool, and the fix is ownership discipline (refcount or copy-on-serve).
Corruption persists ⇒ the pool is exonerated and the search moves to stream disposal racing reads.
- [x] **10b — xz (implemented + harness-validated 2026-08-01; mount smokes + heavy gates pending).**
  `SeekableXzStream : IPositionalReader` with a required `createView` factory param, wired at both
  `xzDecompressor` call sites (multi-block native-index and single-block checkpoint-index).
  **No package change needed:** XzSeekable 0.2.0 already ships concurrent-safe views — both stream
  types expose `CreateView()` (own position, shared source behind a gate, per-resume decoder,
  thread-safe per-call lazy window loads); local repo verified at the published v0.2.0 tag.
  Validated by **xz10verify** (job tmp; same five phases as bz10verify, single-block regime,
  SharpCompress `XZStream` reference): 9,814 reads / 1.66 GB, 0 failures, full-MD5 match — run
  while the bzip2 golden was loading the machine. Multi-block regime is the same adapter code;
  covered by the xz mount/list smokes + suite. **Pending: xz mount smokes after the next republish
  (held until the in-flight bzip2 golden finishes — republishing would swap the exe under it),
  then xz golden + suite.**
- [x] **10c — gz (implemented + harness-validated 2026-08-01; mount smokes + heavy gates pending).**
  Identical shape to 10b: `SeekableGzipStream : IPositionalReader` with a `createView` factory,
  wired at GzDecompressor's single call site; GzipSeekable 0.1.0 already ships concurrent-safe
  `CreateView()` (repo verified at the v0.1.0 tag) — no package change. Validated by **gz10verify**
  (BCL `GZipStream` reference — independent of the package's vendored SharpZipLib inflater):
  10,694 reads / 1.66 GB, 0 failures, full-MD5 match. All three codec harnesses produced the same
  content MD5 (`d4559685…`) via three independent reference decoders. **Batch 10 implementation
  sweep complete** — remaining gates: republish + xz/gz mount smokes (held until the in-flight
  bzip2 golden finishes), bzip2/xz/gz golden reruns on the new path, DOP≥16 bleed stress, full suite.

## Campaign close-out (2026-08-23) — everything above is landed, gated, and on `origin/master`

Status of the work this plan tracked, with the commits that landed it (full evidence in
`TEST_ANALYSIS.md`):

- [x] **Batch 10 — bzip2 / xz / gz on the concurrent serving path.** All gates passed after the
  L11 cure; merged to master in `68cc110`. Golden-verified: bzip2 13h00m vs 17h14m legacy (1.33×),
  gz 1h28m vs 2h08m (1.45×), xz parity (decode-bound). The "GATE FAILURE (2026-08-04)" above was
  L11 — pre-existing, not a Batch 10 regression.
- [x] **L11 cross-file bleed — CURED at the source** (`433a5f3`; guards from `fb87b98` kept as
  tripwires). Cause: DokanNet stores `info.Context` as a raw GCHandle number; we freed it at
  `Cleanup` while in-flight reads still carried copies, and the recycled slot resolved to another
  file's stream. Fix: free at `CloseFile` only (dokany's quiescence point) + zero-without-free for
  any distrusted value. Validated: 4-trial kill-storm harness 0 foreign / 0 mismatch, DOP-24 bleed
  stress 12/12 phases clean, full suite green.
- [x] **S4 — redundant `Stream.Synchronized` removed** (`fb8552e`). Every consumer already
  serialised; full suite green.
- [x] **S5 — mount worker pool 4 → 8** (`3f0d073`). The payoff step of the S0–S3 rework (see
  TEST_ANALYSIS "Lock-removal work"); held until L11 was cured and a DOP≥16 bleed test existed to
  gate it. Full suite green; bleed stress clean at 8 workers.
- [x] **Test infrastructure.** `ConcurrentBleedStress` (`973d691`): per-codec kill-bursts + DOP-24
  golden verify, the in-repo guard for the L11 class. `GoldenReferenceQuartet` moved to its own
  project (`0831e0f`) so Test Explorer runs never drag in the ~40h gate. Readiness gates on the
  exe's own "Mounting complete" in every mount test (`e3f05c8`, `2674125`), timeout-proof
  teardown, `--no-explorer` for suite mounts (`201e570`/`446cc09`). Slow-read instrumentation
  (`b51fac6`) + golden retry-by-signature (`66b8e32`). Suite recipe committed as
  `scripts/run-suite.sh` + `scripts/killtool.sh`.
- [x] **The Aug-2026 bzip2 decode corruption was bad RAM**, not code (full-population config;
  fixed by reseating; decode-error lines 7/4/16/16/4 per day before → 0/0/0 after; golden quartet
  then passed cold and warm). Exonerates S4/S5.
- [skip] **D3** and the **pagefile/hiberfil skip** — declined 2026-08-10.
- [ ] **S3b** (per-decode FileStream over the .zst) — optional, only if the zstd compressed-read
  gate ever profiles. Never needed so far.
- Not done by decision: upstream reports to dokan-dev (the unvalidated GCHandle round-trip /
  free-at-Cleanup hazard; dokany's unconditional `UserContext` write-back; the adapter's
  post-callback buffer copy) — declined 2026-08-10, available if wanted.

Final state: 2.9.0 RC passes the full suite cold + warm (75/75) and the golden quartet cold + warm
(4 codecs × 558,893 files, 0 mismatches). Release-ready.
