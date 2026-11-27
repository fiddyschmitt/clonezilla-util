using lib7Zip;
using libClonezilla.Extractors;
using libPartclone;
using Serilog;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;

namespace libClonezilla.Partitions
{
    /// <summary>
    /// Finds the files of an NTFS volume whose data isn't all in its partclone image, and marks their entries
    /// (<see cref="ArchiveEntry.MissingData"/>).
    ///
    /// partclone stores the clusters the volume's $Bitmap shows in use. On a volume Windows shut down cleanly, that is
    /// all of every file's data. A volume imaged before Windows had finished with it (after a crash or a forced power-off,
    /// its journal not yet replayed) can hold files whose newest clusters its $Bitmap doesn't show yet. partclone skipped
    /// them, so they read as zeros. A plain file reads zeros there. An NTFS- or WOF-compressed file can't be decompressed
    /// there, so <see cref="PooledNativeItemStream"/> reads zeros for the parts it can't decode.
    ///
    /// Windows marks a volume's $LogFile clean when it dismounts the volume, so only a volume whose $LogFile isn't marked
    /// clean is checked. The check reads the whole MFT, so it runs when the partition's file list is made, and the marks
    /// are cached with the list.
    ///
    /// A file's streams are assembled the way NTFS assembles them: from its base record and the extension records its
    /// $ATTRIBUTE_LIST names. Only when that list can't be read (its clusters weren't stored either) does it fall back on
    /// every in-use extension record that names the file as its base, as 7-Zip does.
    /// </summary>
    public static class NtfsMissingData
    {
        const string MftPath = @"[SYSTEM]\$MFT";
        const string LogFilePath = @"[SYSTEM]\$LogFile";
        const string WofBackingStream = "WofCompressedData";

        /// <summary>
        /// Marks the entries whose data isn't all in the image, when the partition is an NTFS volume imaged by partclone
        /// (<paramref name="contentMap"/> tells which of its bytes the image holds) whose $LogFile isn't marked clean.
        /// <paramref name="entries"/> must come from 7-Zip, so that <see cref="ArchiveEntry.INode"/> is set. Returns how
        /// many entries it marked. A failure is logged, and marks nothing.
        /// </summary>
        public static int Mark(List<ArchiveEntry> entries, IExtractor extractor, Func<Stream> volumeFactory, IPartcloneContentMap? contentMap, string logPrefix)
        {
            if (contentMap == null) return 0;   //not a partclone image, so the image holds all of the volume

            long mftSize = -1;
            var hasLogFile = false;
            foreach (var entry in entries)
            {
                if (entry.IsFolder || entry.IsAltStream) continue;
                if (entry.Path == MftPath) mftSize = entry.Size;
                else if (entry.Path == LogFilePath) hasLogFile = true;
            }
            if (mftSize <= 0 || !hasLogFile) return 0;   //not NTFS

            try
            {
                using var volume = volumeFactory();
                var geometry = ReadGeometry(volume);
                if (geometry == null) return 0;

                bool? clean;
                using (var log = extractor.Extract(LogFilePath))
                {
                    clean = LogFileIsClean(log);
                }
                if (clean == true)
                {
                    Log.Debug($"{logPrefix} The volume's $LogFile is marked clean, so the image holds all of its files' data.");
                    return 0;
                }

                var state = clean == null ? "The volume's $LogFile can't be read" : "The volume's $LogFile isn't marked clean";
                if (!entries.Any(entry => entry.INode >= 0))
                {
                    Log.Warning($"{logPrefix} {state}, but its files can't be checked for data the image lacks: 7-Zip gave no MFT record numbers.");
                    return 0;
                }

                Log.Information($"{logPrefix} {state}, so Windows may not have finished with the volume before it was imaged, and the image may lack " +
                                $"some of its last writes. Checking each file's data against the image.");
                var stopwatch = Stopwatch.StartNew();
                Dictionary<long, HashSet<string>> damaged;
                long filesChecked;
                using (var mft = extractor.Extract(MftPath))
                {
                    damaged = FindDamagedStreams(mft, mftSize, volume, geometry, contentMap, out filesChecked);
                }
                var marked = MarkEntries(entries, damaged);
                Log.Information($"{logPrefix} Checked {filesChecked:N0} file(s) in {stopwatch.Elapsed.TotalSeconds:N1}s: {damaged.Count:N0} have data that isn't in the image.");
                return marked;
            }
            catch (Exception ex)
            {
                Log.Warning($"{logPrefix} Could not check which files have data that isn't in the image: {ex.Message}");
                return 0;
            }
        }

        //marks each entry of a damaged stream: a file's unnamed stream (or a WOF file's WofCompressedData, which holds its
        //content) marks the file under each of its names, and a named stream marks that alternate data stream
        static int MarkEntries(List<ArchiveEntry> entries, Dictionary<long, HashSet<string>> damaged)
        {
            var marked = 0;
            foreach (var entry in entries)
            {
                if (entry.IsFolder || entry.INode < 0 || !damaged.TryGetValue(entry.INode, out var streams)) continue;

                var missing = entry.IsAltStream
                    ? streams.Contains(ArchiveEntry.SplitAltStreamPath(entry.Path).StreamName)
                    : streams.Contains("") || (entry.Wof != null && streams.Contains(WofBackingStream));
                if (!missing) continue;

                entry.MissingData = true;
                marked++;
            }
            return marked;
        }

        internal sealed record Geometry(int ClusterSize, int RecordSize);

        //the cluster and MFT record sizes from the volume's boot sector, or null if it isn't an NTFS boot sector
        internal static Geometry? ReadGeometry(Stream volume)
        {
            var boot = new byte[512];
            volume.Seek(0, SeekOrigin.Begin);
            volume.ReadExactly(boot);
            if (Encoding.ASCII.GetString(boot, 3, 8) != "NTFS    ") return null;

            int bytesPerSector = U16(boot, 0x0B);
            int sectorsPerClusterByte = boot[0x0D];
            long sectorsPerCluster = sectorsPerClusterByte <= 0x80 ? sectorsPerClusterByte : 1L << (256 - sectorsPerClusterByte);
            long clusterSize = bytesPerSector * sectorsPerCluster;
            int clustersPerRecord = (sbyte)boot[0x40];
            long recordSize = clustersPerRecord < 0 ? 1L << Math.Min(-clustersPerRecord, 31) : clustersPerRecord * clusterSize;

            static bool PowerOfTwoIn(long value, long min, long max) => value >= min && value <= max && (value & (value - 1)) == 0;
            if (!PowerOfTwoIn(bytesPerSector, 256, 4096) || !PowerOfTwoIn(clusterSize, 256, 2L << 20) || !PowerOfTwoIn(recordSize, 256, 64 * 1024)) return null;
            return new Geometry((int)clusterSize, (int)recordSize);
        }

        // ------------------------------------------------------------------------------------------------------------
        // $LogFile
        // ------------------------------------------------------------------------------------------------------------

        const uint RestartPageMagic = 0x52545352;   //"RSTR"
        const ushort NoClient = 0xFFFF;             //LOGFILE_NO_CLIENT
        const ushort VolumeIsClean = 0x0002;        //RESTART_VOLUME_IS_CLEAN

        //The state a restart page of $LogFile records: the newer page (the higher current LSN) is the volume's
        internal readonly record struct RestartArea(long CurrentLsn, ushort ClientInUseList, ushort Flags)
        {
            //as ntfs-3g reads it: clean when no log client is in use, or when Windows marked the volume clean
            public bool IsClean => ClientInUseList == NoClient || (Flags & VolumeIsClean) != 0;
        }

        /// <summary>
        /// Whether the volume was cleanly dismounted, from its $LogFile's two restart pages: the newer one counts. True too
        /// for a log that was reset (all 0xFF), as ntfs-3g leaves it. Null when neither page can be read.
        /// </summary>
        internal static bool? LogFileIsClean(Stream log)
        {
            var first = ReadUpTo(log, 0, 4096);
            if (first.Length > 0 && first.All(b => b == 0xFF)) return true;

            //the page size is in each page's header; 4 KiB on Windows
            var pageSize = first.Length >= 0x14 ? (int)Math.Min(U32(first, 0x10), 64 * 1024u) : 4096;
            if (pageSize < 512 || (pageSize & (pageSize - 1)) != 0) pageSize = 4096;
            if (pageSize > first.Length) first = ReadUpTo(log, 0, pageSize);

            var pages = new[] { ParseRestartPage(first), ParseRestartPage(ReadUpTo(log, pageSize, pageSize)) };
            RestartArea? newest = null;
            foreach (var page in pages)
            {
                if (page is { } area && (newest == null || area.CurrentLsn > newest.Value.CurrentLsn)) newest = area;
            }
            return newest?.IsClean;
        }

        //a restart page's restart area, or null if the page isn't one (another magic, or torn: its update sequence fails)
        internal static RestartArea? ParseRestartPage(byte[] page)
        {
            if (page.Length < 0x20 || U32(page, 0) != RestartPageMagic) return null;
            if (!ApplyFixups(page)) return null;

            int area = U16(page, 0x18);
            if (area + 0x10 > page.Length) return null;
            return new RestartArea(I64(page, area), U16(page, area + 0xC), U16(page, area + 0xE));
        }

        static byte[] ReadUpTo(Stream stream, long position, int count)
        {
            var buffer = new byte[count];
            stream.Seek(position, SeekOrigin.Begin);
            var total = 0;
            while (total < count)
            {
                var n = stream.Read(buffer, total, count - total);
                if (n == 0) break;
                total += n;
            }
            return total == count ? buffer : buffer[..total];
        }

        // ------------------------------------------------------------------------------------------------------------
        // The MFT
        // ------------------------------------------------------------------------------------------------------------

        const uint FileRecordMagic = 0x454C4946;   //"FILE"
        const uint AttrAttributeList = 0x20;
        const uint AttrData = 0x80;
        const uint AttrEnd = 0xFFFFFFFF;
        const ulong RecordMask = (1UL << 48) - 1;
        const int MaxAttributeListBytes = 16 << 20;

        //A non-resident $DATA attribute of one record: a piece of a stream. A stream's first piece (LowVcn 0) holds its
        //sizes. Runs are (vcn, length, lcn) triples, lcn -1 for a sparse run.
        sealed class Piece(string name, long lowVcn, long initializedSize, long[] runs)
        {
            public readonly string Name = name;
            public readonly long LowVcn = lowVcn;
            public readonly long InitializedSize = initializedSize;
            public readonly long[] Runs = runs;
        }

        sealed record ExtensionRecord(long BaseRecord, ushort BaseSequence, List<Piece> Pieces);

        //A file with an $ATTRIBUTE_LIST, assembled once every record has been read. ListedRecords are the records its list
        //names, null when the list can't be read.
        sealed class ListedFile(long record, ushort sequence, AttributeListLocation list, List<Piece> pieces)
        {
            public readonly long Record = record;
            public readonly ushort Sequence = sequence;
            public readonly AttributeListLocation List = list;
            public readonly List<Piece> Pieces = pieces;
            public HashSet<long>? ListedRecords;

            //where a non-resident list starts on the volume, so the lists can be read in that order
            public long FirstLcn
            {
                get
                {
                    for (var i = 0; i < List.Runs.Length; i += 3)
                        if (List.Runs[i + 2] >= 0) return List.Runs[i + 2];
                    return long.MaxValue;
                }
            }
        }

        /// <summary>
        /// Reads every record of the MFT (<paramref name="mftSize"/> bytes of <paramref name="mft"/>), and returns, for each
        /// in-use file with clusters below a stream's initialized size that <paramref name="contentMap"/> says the image
        /// doesn't hold, the names of those streams ("" for the unnamed one).
        /// </summary>
        internal static Dictionary<long, HashSet<string>> FindDamagedStreams(Stream mft, long mftSize, Stream volume, Geometry geometry,
                                                                            IPartcloneContentMap contentMap, out long filesChecked)
        {
            var damaged = new Dictionary<long, HashSet<string>>();
            var extensions = new Dictionary<long, ExtensionRecord>();
            var extensionsOf = new Dictionary<long, List<long>>();
            var listedFiles = new List<ListedFile>();
            filesChecked = 0;

            void Check(long record, List<Piece> pieces)
            {
                foreach (var stream in pieces.GroupBy(piece => piece.Name, StringComparer.Ordinal))
                {
                    if (StreamHasUnstoredClusters(stream, geometry.ClusterSize, contentMap))
                    {
                        if (!damaged.TryGetValue(record, out var names)) damaged[record] = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        names.Add(stream.Key);
                    }
                }
            }

            var recordSize = geometry.RecordSize;
            var recordCount = mftSize / recordSize;
            var chunk = new byte[Math.Max(1, (1 << 20) / recordSize) * recordSize];
            var pieces = new List<Piece>();
            var total = Stopwatch.StartNew();
            var reading = new Stopwatch();
            mft.Seek(0, SeekOrigin.Begin);
            for (long record = 0; record < recordCount;)
            {
                var bytes = (int)Math.Min(chunk.Length / recordSize, recordCount - record) * recordSize;
                reading.Start();
                mft.ReadExactly(chunk, 0, bytes);
                reading.Stop();
                for (var offset = 0; offset < bytes; offset += recordSize, record++)
                {
                    var rec = chunk.AsSpan(offset, recordSize);
                    if (U32(rec, 0) != FileRecordMagic || !ApplyFixups(rec)) continue;
                    if ((U16(rec, 0x16) & 1) == 0) continue;   //not in use

                    pieces.Clear();
                    var attributeList = ReadAttributes(rec, pieces);
                    var baseReference = U64(rec, 0x20);
                    var baseRecord = (long)(baseReference & RecordMask);
                    if (baseRecord != 0)
                    {
                        if (pieces.Count == 0) continue;
                        extensions[record] = new ExtensionRecord(baseRecord, (ushort)(baseReference >> 48), [.. pieces]);
                        if (!extensionsOf.TryGetValue(baseRecord, out var ofBase)) extensionsOf[baseRecord] = ofBase = [];
                        ofBase.Add(record);
                        continue;
                    }

                    filesChecked++;
                    if (attributeList == null)
                        Check(record, pieces);
                    else
                        listedFiles.Add(new ListedFile(record, U16(rec, 0x10), attributeList.Value, [.. pieces]));
                }
            }

            //The lists that aren't resident are read from their clusters now, in the order they lie on the volume, which
            //costs far fewer decodes of the image than reading each as its file turned up
            var listReading = Stopwatch.StartNew();
            var listsRead = 0;
            foreach (var file in listedFiles.OrderBy(file => file.List.Resident != null ? -1 : file.FirstLcn))
            {
                var value = file.List.Resident;
                if (value == null)
                {
                    value = ReadNonResident(volume, file.List, geometry.ClusterSize);
                    listsRead++;
                }
                file.ListedRecords = ListedDataRecords(value);
            }
            listReading.Stop();
            Log.Debug($"MFT check: {recordCount:N0} records read in {reading.Elapsed.TotalSeconds:N1}s; {listedFiles.Count:N0} files have an attribute list, " +
                      $"{listsRead:N0} of them read from its clusters in {listReading.Elapsed.TotalSeconds:N1}s; {total.Elapsed.TotalSeconds:N1}s in all so far.");

            //A file with an attribute list: its pieces in the extension records the list names. When the list can't be
            //read, every in-use extension record that names the file, with its sequence number, as its base.
            foreach (var file in listedFiles)
            {
                var all = new List<Piece>(file.Pieces);
                IEnumerable<long> others = file.ListedRecords ?? (IEnumerable<long>?)extensionsOf.GetValueOrDefault(file.Record) ?? [];
                foreach (var other in others)
                {
                    if (other == file.Record || !extensions.TryGetValue(other, out var extension) || extension.BaseRecord != file.Record) continue;
                    if (file.ListedRecords == null && extension.BaseSequence != file.Sequence) continue;
                    all.AddRange(extension.Pieces);
                }
                Check(file.Record, all);
            }

            return damaged;
        }

        //Whether any cluster of the stream below its initialized size isn't in the image: past that size a stream reads
        //as zeros whatever its clusters hold. A run past the end of the image counts as not in it.
        static bool StreamHasUnstoredClusters(IEnumerable<Piece> stream, int clusterSize, IPartcloneContentMap contentMap)
        {
            var first = stream.FirstOrDefault(piece => piece.LowVcn == 0);
            if (first == null || first.InitializedSize <= 0) return false;
            var initializedClusters = (first.InitializedSize + clusterSize - 1) / clusterSize;

            foreach (var piece in stream)
            {
                var runs = piece.Runs;
                for (var i = 0; i < runs.Length; i += 3)
                {
                    long vcn = runs[i], length = runs[i + 1], lcn = runs[i + 2];
                    if (lcn < 0) continue;   //sparse: no clusters
                    var end = Math.Min(vcn + length, initializedClusters);
                    if (end <= vcn) continue;
                    if (AnyUnstored(contentMap, lcn * clusterSize, (end - vcn) * clusterSize)) return true;
                }
            }
            return false;
        }

        static bool AnyUnstored(IPartcloneContentMap contentMap, long position, long length)
        {
            while (length > 0)
            {
                var location = contentMap.Locate(position, (int)Math.Min(length, int.MaxValue));
                if (!location.IsPopulated || location.Length <= 0) return true;
                position += location.Length;
                length -= location.Length;
            }
            return false;
        }

        //where a record's $ATTRIBUTE_LIST is: its value (resident), or its runs and size
        readonly record struct AttributeListLocation(byte[]? Resident, long[] Runs, long Size);

        //Adds the record's non-resident $DATA attributes to pieces, and returns its $ATTRIBUTE_LIST, if it has one. Stops
        //at an attribute whose header doesn't fit the record.
        static AttributeListLocation? ReadAttributes(ReadOnlySpan<byte> rec, List<Piece> pieces)
        {
            AttributeListLocation? attributeList = null;
            var end = (int)Math.Min(U32(rec, 0x18), (uint)rec.Length);
            int position = U16(rec, 0x14);
            while (position + 0x18 <= end)
            {
                var type = U32(rec, position);
                if (type == AttrEnd) break;
                var length = U32(rec, position + 4);
                if (length < 0x18 || length > end - position) break;
                var attribute = rec.Slice(position, (int)length);
                var nonResident = attribute[8] != 0;

                if (type == AttrData && nonResident && attribute.Length >= 0x40)
                {
                    var lowVcn = I64(attribute, 0x10);
                    var initializedSize = lowVcn == 0 ? I64(attribute, 0x38) : 0;
                    pieces.Add(new Piece(AttributeName(attribute), lowVcn, initializedSize, DecodeRuns(attribute, U16(attribute, 0x20), lowVcn)));
                }
                else if (type == AttrAttributeList)
                {
                    if (!nonResident)
                    {
                        var valueLength = U32(attribute, 0x10);
                        int valueOffset = U16(attribute, 0x14);
                        if (valueOffset <= attribute.Length && valueLength <= (uint)(attribute.Length - valueOffset))
                            attributeList = new AttributeListLocation(attribute.Slice(valueOffset, (int)valueLength).ToArray(), [], 0);
                    }
                    else if (attribute.Length >= 0x40)
                    {
                        attributeList = new AttributeListLocation(null, DecodeRuns(attribute, U16(attribute, 0x20), I64(attribute, 0x10)), I64(attribute, 0x30));
                    }
                }

                position += (int)length;
            }
            return attributeList;
        }

        static string AttributeName(ReadOnlySpan<byte> attribute)
        {
            int nameLength = attribute[9], nameOffset = U16(attribute, 0x0A);
            if (nameLength == 0 || nameOffset + nameLength * 2 > attribute.Length) return "";
            return Encoding.Unicode.GetString(attribute.Slice(nameOffset, nameLength * 2));
        }

        //An attribute's mapping pairs, as (vcn, length, lcn) triples (lcn -1 for a sparse run). Each pair is a header
        //byte (the low nibble the length's size, the high nibble the LCN delta's size; 0 for a sparse run), the length,
        //then the signed delta from the previous run's LCN. Decoding stops at a pair that doesn't make sense.
        internal static long[] DecodeRuns(ReadOnlySpan<byte> attribute, int runsOffset, long lowVcn)
        {
            var runs = new List<long>();
            long vcn = lowVcn, lcn = 0;
            var position = runsOffset;
            while (position < attribute.Length && attribute[position] != 0)
            {
                int header = attribute[position++];
                int lengthSize = header & 0xF, deltaSize = header >> 4;
                if (lengthSize == 0 || lengthSize > 8 || deltaSize > 8 || position + lengthSize + deltaSize > attribute.Length) break;

                long length = 0;
                for (var i = 0; i < lengthSize; i++) length |= (long)attribute[position + i] << (8 * i);
                position += lengthSize;
                if (length <= 0) break;

                if (deltaSize == 0)
                {
                    runs.Add(vcn); runs.Add(length); runs.Add(-1);
                }
                else
                {
                    long delta = 0;
                    for (var i = 0; i < deltaSize; i++) delta |= (long)attribute[position + i] << (8 * i);
                    if (deltaSize < 8 && (attribute[position + deltaSize - 1] & 0x80) != 0) delta |= -1L << (8 * deltaSize);
                    position += deltaSize;
                    lcn += delta;
                    if (lcn < 0) break;
                    runs.Add(vcn); runs.Add(length); runs.Add(lcn);
                }
                vcn += length;
            }
            return [.. runs];
        }

        //A non-resident attribute's value, read from its clusters (a sparse run, or a cluster the image doesn't hold,
        //reads as zeros). Empty if its runs lead outside the volume, which makes the list unreadable.
        static byte[] ReadNonResident(Stream volume, AttributeListLocation location, int clusterSize)
        {
            if (location.Size <= 0 || location.Size > MaxAttributeListBytes) return [];
            var value = new byte[location.Size];
            var runs = location.Runs;
            try
            {
                for (var i = 0; i < runs.Length; i += 3)
                {
                    long vcn = runs[i], length = runs[i + 1], lcn = runs[i + 2];
                    var from = vcn * clusterSize;
                    if (from >= value.Length) break;
                    var count = (int)Math.Min(length * clusterSize, value.Length - from);
                    if (lcn < 0) continue;
                    volume.Seek(lcn * clusterSize, SeekOrigin.Begin);
                    volume.ReadExactly(value, (int)from, count);
                }
            }
            catch (EndOfStreamException)
            {
                return [];
            }
            return value;
        }

        //The records an $ATTRIBUTE_LIST names for $DATA attributes, or null if it has no entries (it can't be read: a
        //list always names at least the base record's own attributes)
        static HashSet<long>? ListedDataRecords(byte[] list)
        {
            var records = new HashSet<long>();
            var entries = 0;
            var position = 0;
            while (position + 0x1A <= list.Length)
            {
                var type = U32(list, position);
                int length = U16(list, position + 4);
                if (length < 0x1A || position + length > list.Length) break;
                entries++;
                if (type == AttrData) records.Add((long)(U64(list, position + 0x10) & RecordMask));
                position += length;
            }
            return entries == 0 ? null : records;
        }

        //Applies a multi-sector record's update sequence (FILE records, $LogFile pages): the last two bytes of each of its
        //sectors were saved in its update sequence array and replaced by the update sequence number. False if the array
        //doesn't fit, or a sector doesn't end with the number (a torn write).
        internal static bool ApplyFixups(Span<byte> record)
        {
            int arrayOffset = U16(record, 4), count = U16(record, 6);
            if (count < 2 || arrayOffset + count * 2 > record.Length) return false;
            var sectorSize = record.Length / (count - 1);
            if (sectorSize < 256 || sectorSize * (count - 1) != record.Length) return false;

            var number = U16(record, arrayOffset);
            for (var i = 1; i < count; i++)
            {
                var sectorEnd = i * sectorSize - 2;
                if (U16(record, sectorEnd) != number) return false;
                record[sectorEnd] = record[arrayOffset + i * 2];
                record[sectorEnd + 1] = record[arrayOffset + i * 2 + 1];
            }
            return true;
        }

        static ushort U16(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(b[offset..]);
        static uint U32(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(b[offset..]);
        static ulong U64(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(b[offset..]);
        static long I64(ReadOnlySpan<byte> b, int offset) => BinaryPrimitives.ReadInt64LittleEndian(b[offset..]);
    }
}
