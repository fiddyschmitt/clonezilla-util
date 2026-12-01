using lib7Zip;
using lib7Zip.Native;
using libClonezilla.Cache;
using libClonezilla.Extractors;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace clonezilla_util_tests.Ntfs
{
    /// <summary>
    /// Entries whose content isn't in the image - a WIMBoot file, backed by an external .wim, a WOF file lib7zNative
    /// can't decode, or an online-only cloud file that was never downloaded - are left out of list, extract and mount,
    /// rather than served as zeros. The cached file list keeps them, marked, so every run can say how many were left out.
    /// </summary>
    [TestClass]
    public class UnavailableEntriesTests
    {
        static List<ArchiveEntry> Entries() =>
        [
            new("Windows") { IsFolder = true },
            new(@"Windows\a.dll") { Wof = WofAlgorithm.Xpress8K },
            new(@"Windows\b.dll") { Unavailable = ContentUnavailable.WofExternal },
            new(@"Windows\b.dll:Zone.Identifier") { IsAltStream = true },
            new(@"Windows\c.dll") { Unavailable = ContentUnavailable.WofUnsupported },
            new(@"Windows\d.txt"),
            new(@"Windows\d.txt:stream") { IsAltStream = true },
            new(@"Users\u\OneDrive\e.pdf") { Unavailable = ContentUnavailable.OnlineOnly, Size = 1000 },
            new(@"Users\u\OneDrive\e.pdf:Zone.Identifier") { IsAltStream = true },
            new(@"Users\u\OneDrive\f.pdf") { Size = 1000 },   //downloaded, so served
        ];

        [TestMethod]
        public void LeavesOutUnavailableFiles_AndTheirStreams()
        {
            var kept = UnavailableEntries.Exclude(Entries(), "[test]");
            CollectionAssert.AreEqual(
                new[] { "Windows", @"Windows\a.dll", @"Windows\d.txt", @"Windows\d.txt:stream", @"Users\u\OneDrive\f.pdf" },
                kept.Select(entry => entry.Path).ToArray());
        }

        [TestMethod]
        public void WithNothingUnavailable_ReturnsTheListAsIs()
        {
            var entries = Entries().Where(entry => entry.Unavailable == ContentUnavailable.None).ToList();
            Assert.AreSame(entries, UnavailableEntries.Exclude(entries, "[test]"));
        }

        [TestMethod]
        public void TheCachedFileList_KeepsTheMarks()
        {
            var json = JsonSerializer.Serialize(Entries(), ArchiveEntryJsonContext.Default.ListArchiveEntry);
            //written only where set, so an ordinary entry's JSON doesn't grow
            Assert.AreEqual(1, json.Split("\"Wof\":").Length - 1, json);
            Assert.AreEqual(3, json.Split("\"Unavailable\":").Length - 1, json);

            var back = JsonSerializer.Deserialize(json, ArchiveEntryJsonContext.Default.ListArchiveEntry)!;
            Assert.AreEqual(WofAlgorithm.Xpress8K, back[1].Wof);
            Assert.IsNull(back[0].Wof);
            Assert.AreEqual(ContentUnavailable.WofExternal, back[2].Unavailable);
            Assert.AreEqual(ContentUnavailable.WofUnsupported, back[4].Unavailable);
            Assert.AreEqual(ContentUnavailable.None, back[5].Unavailable);
            Assert.AreEqual(ContentUnavailable.OnlineOnly, back[7].Unavailable);
            Assert.AreEqual(ContentUnavailable.None, back[9].Unavailable);
        }
    }
}
