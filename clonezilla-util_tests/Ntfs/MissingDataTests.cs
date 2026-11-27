using lib7Zip;
using lib7Zip.Native;
using libClonezilla.Cache;
using libClonezilla.Extractors;
using libClonezilla.Partitions;
using libPartclone;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace clonezilla_util_tests.Ntfs
{
    // An NTFS volume imaged before Windows had finished with it (its journal not replayed, its $LogFile not marked clean)
    // can hold files whose newest clusters its $Bitmap doesn't show in use yet, so partclone didn't store them. When such
    // a partition is listed, the files whose data isn't all in the image are found from the MFT and marked
    // (NtfsMissingData), every run reports them, and a read serves zeros where their data can't be decoded
    // (PooledNativeItemStream), as it already does for their uncompressed parts.
    [TestClass]
    [DoNotParallelize]
    public class MissingDataTests
    {
        const int K = 1024;

        // ---- $LogFile: was the volume cleanly shut down?

        [TestMethod]
        public void LogFile_CleanOrNot_AsWindowsLeftIt()
        {
            //Windows marks the restart area clean when it dismounts the volume
            Assert.AreEqual(true, IsClean(RestartPage(100, 0, 0x0002), RestartPage(99, 0, 0x0002)));
            //imaged while mounted, or after a crash: a client in use, not marked clean
            Assert.AreEqual(false, IsClean(RestartPage(100, 0, 0), RestartPage(99, 0, 0)));
            //no client in use: nothing to replay
            Assert.AreEqual(true, IsClean(RestartPage(100, 0xFFFF, 0), RestartPage(99, 0xFFFF, 0)));
        }

        [TestMethod]
        public void LogFile_TheNewerRestartPageCounts()
        {
            Assert.AreEqual(false, IsClean(RestartPage(99, 0, 0x0002), RestartPage(100, 0, 0)));
            Assert.AreEqual(true, IsClean(RestartPage(100, 0, 0x0002), RestartPage(99, 0, 0)));
        }

        [TestMethod]
        public void LogFile_ATornPageDoesntCount_AResetLogIsClean_AndNoRestartPageIsUnknown()
        {
            //a sector that doesn't end with the update sequence number was written only in part
            var torn = RestartPage(100, 0, 0);
            torn[2 * 512 - 2] ^= 0xFF;
            Assert.AreEqual(true, IsClean(torn, RestartPage(99, 0, 0x0002)));
            Assert.IsNull(IsClean(torn, torn));

            //a reset log is all 0xFF, as ntfs-3g leaves it
            Assert.AreEqual(true, IsClean(Enumerable.Repeat((byte)0xFF, 8 * K).ToArray()));
            Assert.IsNull(IsClean(new byte[8 * K]));
        }

        static bool? IsClean(params byte[][] pages) => NtfsMissingData.LogFileIsClean(new MemoryStream(pages.SelectMany(page => page).ToArray()));

        //A $LogFile restart page as Windows writes it (4 KiB, update sequence applied), recording the given state
        static byte[] RestartPage(long currentLsn, ushort clientInUseList, ushort flags)
        {
            var page = new byte[4 * K];
            "RSTR"u8.CopyTo(page);
            WriteU16(page, 0x04, 0x1E);     //update sequence array
            WriteU16(page, 0x06, 9);        //its number and the 8 sectors' saved bytes
            WriteU32(page, 0x10, 4 * K);    //system page size
            WriteU32(page, 0x14, 4 * K);    //log page size
            WriteU16(page, 0x18, 0x30);     //restart area
            WriteU16(page, 0x1A, 0);        //minor version
            WriteU16(page, 0x1C, 2);        //major version
            BinaryPrimitives.WriteInt64LittleEndian(page.AsSpan(0x30), currentLsn);
            WriteU16(page, 0x38, 1);        //log clients
            WriteU16(page, 0x3C, clientInUseList);
            WriteU16(page, 0x3E, flags);
            ProtectSectors(page, 0x1E, 9, 7);
            return page;
        }

        // ---- The MFT: a file's streams assembled the way NTFS assembles them

        const int ClusterSize = 4 * K, RecordSize = 1 * K;

        [TestMethod]
        [DataRow(1001L, 20L, "", DisplayName = "a file's cluster")]
        [DataRow(1100L, 20L, "ads", DisplayName = "an alternate data stream's cluster")]
        [DataRow(1200L, 21L, "", DisplayName = "a cluster below the initialized size")]
        [DataRow(1201L, -1L, null, DisplayName = "a cluster past the initialized size: reads as zeros anyway")]
        [DataRow(1400L, 22L, "", DisplayName = "a cluster in an extension record the attribute list names")]
        [DataRow(1500L, -1L, null, DisplayName = "a cluster in an extension record the attribute list doesn't name")]
        [DataRow(1700L, 25L, "", DisplayName = "attribute list unreadable: a cluster in an extension record naming the file")]
        [DataRow(1800L, -1L, null, DisplayName = "attribute list unreadable: an extension record of the file's predecessor")]
        [DataRow(1900L, -1L, null, DisplayName = "a record not in use")]
        [DataRow(1950L, -1L, null, DisplayName = "a cluster no file uses")]
        public void TheClusterThatIsntStored_MarksTheStreamItBelongsTo(long unstoredLcn, long expectedRecord, string? expectedStream)
        {
            var mft = new byte[30 * RecordSize];
            void Put(long number, byte[] record) => record.CopyTo(mft, number * RecordSize);

            //plain files: their data in their base record
            Put(20, FileRecord(1, 0, 0, DataPiece("", 0, 2, (2, 1000)), DataPiece("ads", 0, 1, (1, 1100))));
            Put(21, FileRecord(1, 0, 0, DataPiece("", 0, 1, (3, 1200))));

            //a file whose attribute list names an extension record, while another extension record claims it unlisted
            Put(22, FileRecord(1, 0, 0, AttributeList((0x80, 22, 0), (0x80, 23, 1)), DataPiece("", 0, 3, (1, 1300))));
            Put(23, FileRecord(1, 22, 1, DataPiece("", 1, 0, (2, 1400))));
            Put(24, FileRecord(1, 22, 1, DataPiece("", 1, 0, (2, 1500))));

            //a file whose attribute list is zeros (its clusters weren't stored either): its extension records are found
            //by the base record they name, with its sequence number
            Put(25, FileRecord(3, 0, 0, ZeroedAttributeList(), DataPiece("", 0, 2, (1, 1600))));
            Put(26, FileRecord(1, 25, 3, DataPiece("", 1, 0, (1, 1700))));
            Put(27, FileRecord(1, 25, 2, DataPiece("", 1, 0, (1, 1800))));

            //a deleted file
            var deleted = FileRecord(1, 0, 0, DataPiece("", 0, 1, (1, 1900)));
            Put(28, deleted);
            UnprotectedFlags(mft, 28, inUse: false);

            var map = new HoleMap(unstoredLcn * ClusterSize, (unstoredLcn + 1) * ClusterSize, 1L << 30);
            var damaged = NtfsMissingData.FindDamagedStreams(new MemoryStream(mft), mft.Length, Stream.Null,
                                                             new NtfsMissingData.Geometry(ClusterSize, RecordSize), map, out var filesChecked);

            Assert.AreEqual(4L, filesChecked, "the in-use base records: 20, 21, 22 and 25");
            if (expectedStream == null)
            {
                Assert.AreEqual(0, damaged.Count, string.Join(", ", damaged.Keys));
                return;
            }
            Assert.AreEqual(1, damaged.Count, string.Join(", ", damaged.Keys));
            CollectionAssert.AreEquivalent(new[] { expectedStream }, damaged[expectedRecord].ToArray());
        }

        //An MFT record as NTFS writes it: in use, a base record or an extension of one, its attributes and the end marker,
        //update sequence applied
        static byte[] FileRecord(ushort sequence, long baseRecord, ushort baseSequence, params byte[][] attributes)
        {
            var record = new byte[RecordSize];
            "FILE"u8.CopyTo(record);
            WriteU16(record, 0x04, 0x30);   //update sequence array
            WriteU16(record, 0x06, 3);      //its number and the 2 sectors' saved bytes
            WriteU16(record, 0x10, sequence);
            WriteU16(record, 0x14, 0x38);   //first attribute
            WriteU16(record, 0x16, 1);      //in use
            var position = 0x38;
            foreach (var attribute in attributes)
            {
                attribute.CopyTo(record, position);
                position += attribute.Length;
            }
            WriteU32(record, position, 0xFFFFFFFF);
            WriteU32(record, 0x18, (uint)(position + 8));
            WriteU32(record, 0x1C, RecordSize);
            BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(0x20), (ulong)baseRecord | ((ulong)baseSequence << 48));
            ProtectSectors(record, 0x30, 3, 1);
            return record;
        }

        //the flags sit in the record's first sector, away from its end, so they can be changed after protecting it
        static void UnprotectedFlags(byte[] mft, long number, bool inUse) => WriteU16(mft, (int)(number * RecordSize) + 0x16, (ushort)(inUse ? 1 : 0));

        //A non-resident $DATA attribute: a piece of a stream, from lowVcn, in runs of (clusters, lcn). The first piece
        //(lowVcn 0) holds the stream's sizes, here all initializedClusters long.
        static byte[] DataPiece(string name, long lowVcn, long initializedClusters, params (long Clusters, long Lcn)[] runs)
        {
            var nameBytes = Encoding.Unicode.GetBytes(name);
            var runsOffset = Align8(0x40 + nameBytes.Length);
            var pairs = MappingPairs(runs);
            var attribute = new byte[Align8(runsOffset + pairs.Length)];
            WriteU32(attribute, 0x00, 0x80);
            WriteU32(attribute, 0x04, (uint)attribute.Length);
            attribute[0x08] = 1;                    //non-resident
            attribute[0x09] = (byte)name.Length;
            WriteU16(attribute, 0x0A, 0x40);        //name offset
            BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x10), lowVcn);
            BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(0x18), lowVcn + runs.Sum(run => run.Clusters) - 1);
            WriteU16(attribute, 0x20, (ushort)runsOffset);
            if (lowVcn == 0)
            {
                foreach (var sizeOffset in new[] { 0x28, 0x30, 0x38 })   //allocated, data, initialized
                    BinaryPrimitives.WriteInt64LittleEndian(attribute.AsSpan(sizeOffset), initializedClusters * ClusterSize);
            }
            nameBytes.CopyTo(attribute, 0x40);
            pairs.CopyTo(attribute, runsOffset);
            return attribute;
        }

        //mapping pairs with 4-byte lengths and LCN deltas
        static byte[] MappingPairs((long Clusters, long Lcn)[] runs)
        {
            var pairs = new List<byte>();
            long previous = 0;
            foreach (var (clusters, lcn) in runs)
            {
                pairs.Add(0x44);
                pairs.AddRange(BitConverter.GetBytes((int)clusters));
                pairs.AddRange(BitConverter.GetBytes((int)(lcn - previous)));
                previous = lcn;
            }
            pairs.Add(0);
            return [.. pairs];
        }

        //A resident $ATTRIBUTE_LIST naming, for each attribute, the record that holds it (with sequence number 1)
        static byte[] AttributeList(params (uint Type, long Record, long LowVcn)[] entries)
        {
            var value = new byte[entries.Length * 0x20];
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = value.AsSpan(i * 0x20);
                BinaryPrimitives.WriteUInt32LittleEndian(entry, entries[i].Type);
                BinaryPrimitives.WriteUInt16LittleEndian(entry[4..], 0x20);
                entry[7] = 0x1A;   //name offset
                BinaryPrimitives.WriteInt64LittleEndian(entry[8..], entries[i].LowVcn);
                BinaryPrimitives.WriteUInt64LittleEndian(entry[0x10..], (ulong)entries[i].Record | (1UL << 48));
            }
            return ResidentAttribute(0x20, value);
        }

        static byte[] ZeroedAttributeList() => ResidentAttribute(0x20, new byte[0x40]);

        static byte[] ResidentAttribute(uint type, byte[] value)
        {
            var attribute = new byte[Align8(0x18 + value.Length)];
            WriteU32(attribute, 0x00, type);
            WriteU32(attribute, 0x04, (uint)attribute.Length);
            WriteU16(attribute, 0x0A, 0x18);
            WriteU32(attribute, 0x10, (uint)value.Length);
            WriteU16(attribute, 0x14, 0x18);
            value.CopyTo(attribute, 0x18);
            return attribute;
        }

        // ---- End to end: 7-Zip's entries of the WinRE partition image, marked

        //runaway protection only: two listings of a 576 MB image held in memory
        [TestMethod, Timeout(10 * 60_000)]
        public void AFileWhoseClusterIsntInTheImage_IsMarked_WhenTheLogFileIsntClean()
        {
            var image = File.ReadAllBytes(StampedEmptyRecordTests.Image);
            var (recordSize, bytesPerSector, records) = StampedEmptyRecordTests.LocateMftRecords(image);
            var clusterSize = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(0x0B)) * image[0x0D];

            //a file with data in clusters, and the $LogFile (record 2)
            var target = records.Where(r => r.Number >= 24)
                                .Select(r => (r.Number, Run: FirstDataRun(image, r.Offset, recordSize, bytesPerSector)))
                                .FirstOrDefault(r => r.Run != null);
            if (target.Run is not { } run) { Assert.Inconclusive("the image has no file with data in clusters"); return; }
            if (FirstDataRun(image, records.Single(r => r.Number == 2).Offset, recordSize, bytesPerSector) is not { } logRun || logRun.Clusters * clusterSize < 8 * K)
            {
                Assert.Inconclusive("the image's $LogFile doesn't start with two restart pages in one run");
                return;
            }
            var map = new HoleMap(run.Lcn * clusterSize, (run.Lcn + 1) * clusterSize, image.Length);

            //cleanly shut down: the image holds every file's data, so nothing is checked
            SetLogState(image, logRun.Lcn * clusterSize, clean: true);
            Assert.AreEqual(0, MarkedEntries(image, map).Count, "a volume whose $LogFile is marked clean isn't checked");

            //not cleanly shut down: the file is marked, under each of its names, and nothing else is
            SetLogState(image, logRun.Lcn * clusterSize, clean: false);
            var marked = MarkedEntries(image, map);
            Assert.AreNotEqual(0, marked.Count, $"MFT record {target.Number}'s cluster {run.Lcn} isn't in the image, but nothing was marked");
            foreach (var entry in marked)
            {
                Assert.AreEqual(target.Number, entry.INode, entry.Path);
                Assert.IsFalse(entry.IsAltStream, entry.Path);
            }
        }

        static List<ArchiveEntry> MarkedEntries(byte[] image, IPartcloneContentMap map)
        {
            using var pool = new NativeExtractorPool(() => new MemoryStream(image, writable: false), SevenZipUtility.SevenZipDll(), 1);
            var entries = pool.GetFileList().ToList();
            NtfsMissingData.Mark(entries, pool, () => new MemoryStream(image, writable: false), map, "[test]");
            return entries.Where(entry => entry.MissingData).ToList();
        }

        //Both restart pages of the $LogFile at logOffset: marked clean with no client in use, or a client in use and not
        //marked clean. The restart area sits in each page's first sector, away from its end, so the update sequence holds.
        static void SetLogState(byte[] image, long logOffset, bool clean)
        {
            foreach (var page in new[] { logOffset, logOffset + 4 * K })
            {
                Assert.IsTrue(image.AsSpan((int)page, 4).SequenceEqual("RSTR"u8), $"no restart page at {page}");
                var area = (int)page + BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan((int)page + 0x18));
                var flags = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan(area + 0xE));
                WriteU16(image, area + 0xC, clean ? (ushort)0xFFFF : (ushort)0);
                WriteU16(image, area + 0xE, clean ? (ushort)(flags | 2) : (ushort)(flags & ~2));
            }
        }

        //A record's unnamed $DATA, if it's a base record in use whose unnamed $DATA is non-resident, uncompressed and
        //initialized: its first run of clusters
        static (long Lcn, long Clusters)? FirstDataRun(byte[] image, long offset, int recordSize, int bytesPerSector)
        {
            var record = image.AsSpan((int)offset, recordSize).ToArray();
            if (!record.AsSpan(0, 4).SequenceEqual("FILE"u8) || (BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x16)) & 3) != 1) return null;
            if (BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(0x20)) != 0) return null;
            int arrayOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(4)), count = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(6));
            for (var i = 1; i < count; i++)
            {
                record[i * bytesPerSector - 2] = record[arrayOffset + 2 * i];
                record[i * bytesPerSector - 1] = record[arrayOffset + 2 * i + 1];
            }

            var used = (int)BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(0x18));
            for (int position = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x14)); position + 8 <= used;)
            {
                var type = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(position));
                if (type == 0xFFFFFFFF) break;
                var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(position + 4));
                if (type == 0x80 && record[position + 9] == 0)
                {
                    var a = record.AsSpan(position, length);
                    if (a[8] == 0 || BinaryPrimitives.ReadUInt16LittleEndian(a[0x0C..]) != 0 || a[0x22] != 0) return null;
                    if (BinaryPrimitives.ReadInt64LittleEndian(a[0x10..]) != 0 || BinaryPrimitives.ReadInt64LittleEndian(a[0x38..]) <= 0) return null;
                    var p = BinaryPrimitives.ReadUInt16LittleEndian(a[0x20..]);
                    int lengthSize = a[p] & 0xF, offsetSize = a[p] >> 4;
                    if (lengthSize == 0 || offsetSize == 0) return null;
                    long clusters = 0, lcn = (sbyte)a[p + lengthSize + offsetSize];
                    for (var i = lengthSize; i >= 1; i--) clusters = (clusters << 8) | a[p + i];
                    for (var i = lengthSize + offsetSize - 1; i > lengthSize; i--) lcn = (lcn << 8) | a[p + i];
                    return (lcn, clusters);
                }
                position += length;
            }
            return null;
        }

        // ---- Reads: what can't be decoded reads as zeros

        //A file of the given length whose bytes are a function of their position. A read that touches a range in
        //undecodable fails as 7-Zip fails a unit or chunk it can't decode, and a read past the end returns short.
        static PooledNativeItemStream.BlockReader Reader(long length, params (long From, long To)[] undecodable) => (from, buffer, offset, count) =>
        {
            if (undecodable.Any(range => from < range.To && from + count > range.From)) throw new IOException("can't decode", NativeItemStream.DataError);
            var n = (int)Math.Max(0, Math.Min(count, length - from));
            for (var i = 0; i < n; i++) buffer[offset + i] = ByteAt(from + i);
            return n;
        };

        static byte ByteAt(long position) => (byte)(position * 7 + (position >> 9) + 1);

        static void AssertRead(byte[] buffer, int offset, long from, int count, params (long From, long To)[] zeros)
        {
            for (var i = 0; i < count; i++)
            {
                var position = from + i;
                var expected = zeros.Any(range => position >= range.From && position < range.To) ? (byte)0 : ByteAt(position);
                if (buffer[offset + i] != expected) Assert.Fail($"byte {position}: {buffer[offset + i]}, expected {expected}");
            }
        }

        [TestMethod]
        public void ZeroFill_ZeroesOnlyTheCompressionUnitThatCantBeDecoded()
        {
            //an NTFS-compressed file's 64 KiB units, the third of them not in the image
            var buffer = new byte[10 + 150 * K];
            var got = PooledNativeItemStream.ReadZeroFillingUndecodable(Reader(300 * K, (128 * K, 192 * K)), 100 * K, 150 * K, buffer, 10, out var zeroed);
            Assert.AreEqual(150 * K, got);
            Assert.AreEqual(64L * K, zeroed);
            AssertRead(buffer, 10, 100 * K, 150 * K, (128 * K, 192 * K));
        }

        [TestMethod]
        public void ZeroFill_ZeroesOnlyTheWofChunkThatCantBeDecoded()
        {
            //a WOF file's 8 KiB chunks (XPRESS8K), one of them not in the image
            var buffer = new byte[100 * K];
            var got = PooledNativeItemStream.ReadZeroFillingUndecodable(Reader(100 * K, (40 * K, 48 * K)), 0, 100 * K, buffer, 0, out var zeroed);
            Assert.AreEqual(100 * K, got);
            Assert.AreEqual(8L * K, zeroed);
            AssertRead(buffer, 0, 0, 100 * K, (40 * K, 48 * K));
        }

        [TestMethod]
        public void ZeroFill_StopsWhereTheFileEnds_AndAnyOtherFailureStillFails()
        {
            var buffer = new byte[100 * K];
            var got = PooledNativeItemStream.ReadZeroFillingUndecodable(Reader(70 * K, (0, 4 * K)), 0, 100 * K, buffer, 0, out var zeroed);
            Assert.AreEqual(70 * K, got);
            Assert.AreEqual(4L * K, zeroed);
            AssertRead(buffer, 0, 0, 70 * K, (0, 4 * K));

            //an error reading the image isn't missing data
            PooledNativeItemStream.BlockReader failing = (from, b, o, c) => throw new IOException("the image can't be read", unchecked((int)0x80004005));
            Assert.ThrowsExactly<IOException>(() => PooledNativeItemStream.ReadZeroFillingUndecodable(failing, 0, 8 * K, buffer, 0, out _));
        }

        // ---- The mark: cached with the file list, reported, never left out

        [TestMethod]
        public void TheCachedFileList_KeepsTheMark_NotTheRecordNumber()
        {
            var entries = new List<ArchiveEntry> { new(@"Windows\a.evtx") { MissingData = true, INode = 30 }, new(@"Windows\b.txt") { INode = 31 } };
            var json = JsonSerializer.Serialize(entries, ArchiveEntryJsonContext.Default.ListArchiveEntry);
            Assert.AreEqual(1, json.Split("\"MissingData\":").Length - 1, json);
            Assert.IsFalse(json.Contains("INode"), json);

            var back = JsonSerializer.Deserialize(json, ArchiveEntryJsonContext.Default.ListArchiveEntry)!;
            Assert.IsTrue(back[0].MissingData);
            Assert.IsFalse(back[1].MissingData);
            Assert.AreEqual(-1L, back[0].INode);
        }

        [TestMethod]
        public void EntriesWithMissingData_AreReported_NotLeftOut()
        {
            var entries = new List<ArchiveEntry>
            {
                new("Windows") { IsFolder = true },
                new(@"Windows\a.evtx") { MissingData = true },
                new(@"Windows\b.txt"),
                new(@"Windows\b.txt:stream") { IsAltStream = true, MissingData = true },
            };
            Assert.AreSame(entries, UnavailableEntries.Exclude(entries, "[test]"));
            Assert.AreEqual(2, UnavailableEntries.ReportMissingData(entries, "[test]"));
        }

        // ---- helpers

        //Reports the bytes in [holeFrom, holeTo) as not in the image, and everything else up to length as in it
        sealed class HoleMap(long holeFrom, long holeTo, long length) : IPartcloneContentMap
        {
            public ContentLocation Locate(long position, int count)
            {
                if (position < 0 || position >= length || count <= 0) return new ContentLocation { IsPopulated = false, Length = 0 };
                var end = Math.Min(position + count, length);
                if (position >= holeFrom && position < holeTo) return new ContentLocation { IsPopulated = false, Length = (int)(Math.Min(end, holeTo) - position) };
                if (position < holeFrom) end = Math.Min(end, holeFrom);
                return new ContentLocation { IsPopulated = true, ContentOffset = position, Length = (int)(end - position) };
            }

            public bool RestIsAllNullFrom(long position) => position >= length;
        }

        //Writes the update sequence: each sector's last two bytes saved in the array, and replaced by the number
        static void ProtectSectors(byte[] record, int arrayOffset, int count, ushort number)
        {
            var sectorSize = record.Length / (count - 1);
            WriteU16(record, arrayOffset, number);
            for (var i = 1; i < count; i++)
            {
                var sectorEnd = i * sectorSize - 2;
                record[arrayOffset + 2 * i] = record[sectorEnd];
                record[arrayOffset + 2 * i + 1] = record[sectorEnd + 1];
                WriteU16(record, sectorEnd, number);
            }
        }

        static int Align8(int value) => (value + 7) & ~7;
        static void WriteU16(byte[] b, int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(offset), value);
        static void WriteU32(byte[] b, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(offset), value);
    }
}
