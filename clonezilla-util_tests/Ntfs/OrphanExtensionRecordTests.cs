using lib7Zip;
using lib7Zip.Native;
using System.Buffers.Binary;
using System.Text;

namespace clonezilla_util_tests.Ntfs
{
    // An MFT extension record that's in use and names a file as its base record, though the base record doesn't list it.
    // A volume imaged while Windows still had it mounted can hold one, its journal not yet replayed: one such image had
    // records NTFS had just filled with copies of a file's attributes, before rewriting the base record to list them.
    // 7-Zip's NTFS handler merges every record that names a file as its base, finds the file's data stream twice and
    // refuses it. NTFS reads only the records the base record lists, and so does lib7zNative when 7-Zip refuses a stream.
    // Here a copy of a file's base record, made an extension record of the file, is planted in an unused MFT record of
    // the WinRE partition image.
    [TestClass]
    [DoNotParallelize]
    public class OrphanExtensionRecordTests
    {
        [TestMethod]
        [DataRow(true, DisplayName = "non-resident data")]
        [DataRow(false, DisplayName = "resident data")]
        public void AFileWithAnOrphanExtensionRecord_ReadsAsItDidBefore(bool nonResident)
        {
            var image = File.ReadAllBytes(StampedEmptyRecordTests.Image);
            var (recordSize, bytesPerSector, records) = StampedEmptyRecordTests.LocateMftRecords(image);

            //a file to plant the record for (records below 24 are the volume's own), and an unused record to plant it in
            var target = records.Where(r => r.Number >= 24)
                                .Select(r => (r.Number, r.Offset, File: DescribeFile(image, r.Offset, recordSize, bytesPerSector)))
                                .FirstOrDefault(r => r.File != null && r.File.Value.NonResident == nonResident);
            if (target.File is not { } file) { Assert.Inconclusive($"the image has no file with {(nonResident ? "non-resident" : "resident")} data"); return; }
            var slot = records.First(r => r.Number >= 24 && !InUse(image, r.Offset));

            var before = ReadFile(image, file.Names, file.Size);

            //the copy: in use, its base record the file (with the file's sequence number), its own record number its slot's
            image.AsSpan((int)target.Offset, recordSize).CopyTo(image.AsSpan((int)slot.Offset));
            var sequence = BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan((int)target.Offset + 0x10));
            BinaryPrimitives.WriteUInt64LittleEndian(image.AsSpan((int)slot.Offset + 0x20), (ulong)target.Number | ((ulong)sequence << 48));
            BinaryPrimitives.WriteUInt32LittleEndian(image.AsSpan((int)slot.Offset + 0x2C), (uint)slot.Number);

            var after = ReadFile(image, file.Names, file.Size);

            Assert.IsTrue(after.Length > before.Length, "7-Zip should have merged the planted record (its copies of the file's names list the file again)");
            foreach (var content in after)
            {
                CollectionAssert.AreEqual(before[0], content, $"MFT record {target.Number}, read with the record planted in record {slot.Number}");
            }
        }

        static bool InUse(byte[] image, long offset) =>
            image.AsSpan((int)offset, 4).SequenceEqual("FILE"u8) && (BinaryPrimitives.ReadUInt16LittleEndian(image.AsSpan((int)offset + 0x16)) & 1) != 0;

        //Reads the content of every entry that is the file (each of its names, as 7-Zip lists them), one at a time
        static byte[][] ReadFile(byte[] image, IReadOnlyCollection<string> names, long size)
        {
            using var archive = new SevenZipNativeArchive(new MemoryStream(image, writable: false), SevenZipUtility.SevenZipDll());
            var entries = archive.GetEntries()
                                 .Where(e => !e.IsDir && !e.IsAltStream && e.Size == size && names.Contains(Path.GetFileName(e.Path)))
                                 .ToList();
            Assert.AreNotEqual(0, entries.Count, $"'{string.Join("', '", names)}' isn't listed");
            return entries.Select(e =>
            {
                using var stream = archive.OpenItemStream(e.Index, e.Size);
                var content = new byte[e.Size];
                stream.ReadExactly(content);
                return content;
            }).ToArray();
        }

        //A plain file in this record: in use, a base record with no $ATTRIBUTE_LIST, and one unnamed $DATA attribute
        //(not compressed, sparse or encrypted, and not empty) and no other. Null for anything else.
        static (bool NonResident, long Size, List<string> Names)? DescribeFile(byte[] image, long offset, int recordSize, int bytesPerSector)
        {
            if (!InUse(image, offset)) return null;
            var record = image.AsSpan((int)offset, recordSize).ToArray();
            int usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(4)), usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(6));
            for (var i = 1; i < usaCount; i++)
            {
                record[i * bytesPerSector - 2] = record[usaOffset + 2 * i];
                record[i * bytesPerSector - 1] = record[usaOffset + 2 * i + 1];
            }
            if ((BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x16)) & 2) != 0 || BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(0x20)) != 0) return null;

            var names = new List<string>();
            (bool NonResident, long Size)? data = null;
            var used = (int)BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(0x18));
            for (int pos = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x14)); pos + 8 <= used;)
            {
                var type = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(pos));
                if (type == 0xFFFFFFFF) break;
                var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(pos + 4));
                bool isNonResident = record[pos + 8] != 0, named = record[pos + 9] != 0;
                var flags = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(pos + 0x0C));
                switch (type)
                {
                    case 0x20: return null;
                    case 0x30 when !isNonResident:
                        {
                            var value = pos + BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(pos + 0x14));
                            if (record[value + 0x41] != 2) names.Add(Encoding.Unicode.GetString(record, value + 0x42, record[value + 0x40] * 2));
                            break;
                        }
                    case 0x80:
                        if (named || flags != 0 || data != null) return null;
                        if (!isNonResident) data = (false, BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(pos + 0x10)));
                        else if (BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(pos + 0x10)) == 0 && record[pos + 0x22] == 0)   //all of it, no compression unit
                            data = (true, BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(pos + 0x30)));
                        else return null;
                        break;
                }
                pos += length;
            }
            return data is { } d && d.Size > 0 && names.Count > 0 ? (d.NonResident, d.Size, names) : null;
        }
    }
}
