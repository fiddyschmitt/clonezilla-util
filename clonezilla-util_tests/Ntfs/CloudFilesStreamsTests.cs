using lib7Zip;
using libClonezilla.Extractors;

namespace clonezilla_util_tests.Ntfs
{
    //Inside a sync root, Windows lists none of the Cloud Files platform's own streams ("${3D0CE612-...}.*") but still opens
    //them by name; outside one they're ordinary streams (checked on Windows 11 build 28000). The image test,
    //NtfsFeaturesImageTests, checks the same against a real sync root.
    [TestClass]
    public class CloudFilesStreamsTests
    {
        const string P = CloudFilesStreams.Prefix;

        static ArchiveEntry Stream(string path) => new(path) { IsAltStream = true };
        static ArchiveEntry File(string path) => new(path);
        static ArchiveEntry Folder(string path) => new(path) { IsFolder = true };

        [TestMethod]
        public void PlatformStreams_OnASyncRootAndUnderIt_AreUnlisted()
        {
            var entries = new List<ArchiveEntry>
            {
                Folder("OneDrive"), Stream($"OneDrive:{P}.SyncRootIdentity"),
                File(@"OneDrive\doc.txt"), Stream($@"OneDrive\doc.txt:{P}.Metadata"),
                Stream(@"OneDrive\doc.txt:Zone.Identifier"),
                Stream(@"OneDrive\doc.txt:{3D0CE612-FDEE-43f7-8ACA-957BEC0CCBA0}.NoDollar"),
                File(@"OneDrive\Sub\deep.txt"), Stream($@"onedrive\sub\deep.txt:{P.ToLowerInvariant()}.Metadata"),
                File(@"OneDriveOther\x.txt"), Stream($@"OneDriveOther\x.txt:{P}.Metadata"),
                File(@"Elsewhere\y.txt"), Stream($@"Elsewhere\y.txt:{P}.Metadata"),
            };

            Assert.AreEqual(3, CloudFilesStreams.Mark(entries));
            CollectionAssert.AreEquivalent(
                new[] { $"OneDrive:{P}.SyncRootIdentity", $@"OneDrive\doc.txt:{P}.Metadata", $@"onedrive\sub\deep.txt:{P.ToLowerInvariant()}.Metadata" },
                entries.Where(entry => entry.Unlisted).Select(entry => entry.Path).ToList(),
                "only the platform's streams at or under the sync root: not other streams, not a sibling folder whose name starts the same");
        }

        [TestMethod]
        public void NoSyncRoot_NothingIsUnlisted()
        {
            var entries = new List<ArchiveEntry> { File("a.txt"), Stream($"a.txt:{P}.Metadata") };
            Assert.AreEqual(0, CloudFilesStreams.Mark(entries));
            Assert.IsFalse(entries.Any(entry => entry.Unlisted));
        }

        [TestMethod]
        public void SyncRootAtTheVolumesRoot_HoldsEverything()
        {
            var entries = new List<ArchiveEntry> { Stream($":{P}.SyncRootIdentity"), File(@"a\b.txt"), Stream($@"a\b.txt:{P}.Metadata"), Stream(@"a\b.txt:other") };
            Assert.AreEqual(2, CloudFilesStreams.Mark(entries));
            Assert.IsFalse(entries.Single(entry => entry.Path.EndsWith(":other")).Unlisted);
        }
    }
}
