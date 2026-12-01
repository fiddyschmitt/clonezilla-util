using lib7Zip;
using libDokan.VFS.Files;
using libDokan.VFS.Folders;

namespace clonezilla_util_tests.Ntfs
{
    // NTFS alternate data streams are served the way Windows serves them: never a folder's child, opened as "file:stream"
    // (or "file:stream:$DATA"), and "file::$DATA" is the file itself. They used to be listed as files named "file:stream",
    // which no program could open and which made .NET folder enumeration throw.
    [TestClass]
    public class AlternateStreamPathTests
    {
        sealed class TestFile : FileEntry
        {
            public TestFile(string name, Folder? parent, long length) : base(name, parent) => Length = length;
            public override Stream GetStream() => new MemoryStream(new byte[Length]);
        }

        [TestMethod]
        [DataRow(@"\dir\file.txt:stream", @"\dir\file.txt", "stream")]
        [DataRow(@"\dir\file.txt:stream:$DATA", @"\dir\file.txt", "stream")]
        [DataRow(@"\dir\file.txt:Stream:$data", @"\dir\file.txt", "Stream")]
        [DataRow(@"\dir\file.txt::$DATA", @"\dir\file.txt", null)]
        [DataRow(@"\:rootstream", @"\", "rootstream")]
        public void TrySplitStreamPath_SplitsHostAndStream(string path, string host, string? stream)
        {
            Assert.IsTrue(RootFolder.TrySplitStreamPath(path, out var hostPath, out var streamName));
            Assert.AreEqual(host, hostPath);
            Assert.AreEqual(stream, streamName);
        }

        [TestMethod]
        [DataRow(@"\dir\file.txt")]                       //no stream
        [DataRow(@"\dir\file.txt:")]                      //an empty stream name names nothing
        [DataRow(@"\dir\file.txt:x:$INDEX_ALLOCATION")]   //only data streams are served
        [DataRow(@"\dir\:stream")]                        //no file name
        [DataRow(@"\dir:stream\file.txt")]                //a stream is never a folder
        public void TrySplitStreamPath_RejectsWhatIsNotAStream(string path)
        {
            Assert.IsFalse(RootFolder.TrySplitStreamPath(path, out _, out _));
        }

        [TestMethod]
        public void GetEntryFromPath_ResolvesStreamsLikeWindows()
        {
            var root = new RootFolder(@"L:\");
            var dir = new Folder("dir", root);
            var file = new TestFile("file.txt", dir, 10);
            var stream = new TestFile("Zone.Identifier", null, 3);
            file.AddAlternateStream(stream);
            var folderStream = new TestFile("meta", null, 5);
            dir.AddAlternateStream(folderStream);

            Assert.AreSame(stream, root.GetEntryFromPath(@"\dir\file.txt:Zone.Identifier"));
            Assert.AreSame(stream, root.GetEntryFromPath(@"\dir\file.txt:zone.identifier:$DATA"), "stream names are case-insensitive, and the type may be named");
            Assert.AreSame(file, root.GetEntryFromPath(@"\dir\file.txt::$DATA"), "::$DATA is the file's own data");
            Assert.AreSame(folderStream, root.GetEntryFromPath(@"\dir:meta"));
            Assert.IsNull(root.GetEntryFromPath(@"\dir::$DATA"), "a folder has no data of its own");
            Assert.IsNull(root.GetEntryFromPath(@"\dir\file.txt:nosuch"));
            Assert.IsNull(root.GetEntryFromPath(@"\dir\nosuch.txt:Zone.Identifier"));

            Assert.AreSame(file, stream.StreamHost);
            Assert.IsNull(stream.Parent, "a stream is no folder's child");
            CollectionAssert.AreEqual(new[] { "file.txt" }, dir.Children.Select(child => child.Name).ToArray(), "folder listings show no streams");
            CollectionAssert.AreEqual(new[] { stream }, file.AlternateStreams.ToArray());
        }

        //A Linux file system can name a file with colons (Perl's man pages are named like "File::Spec.3pm.gz"); the literal
        //name wins over reading it as a stream.
        [TestMethod]
        public void GetEntryFromPath_MatchesLiteralColonNamesFirst()
        {
            var root = new RootFolder(@"L:\");
            var man = new Folder("man3", root);
            var page = new TestFile("File::Spec.3pm.gz", man, 1);

            Assert.AreSame(page, root.GetEntryFromPath(@"\man3\File::Spec.3pm.gz"));
        }

        [TestMethod]
        public void AddAlternateStream_RefusesAnEntryAlreadyInAFolder()
        {
            var root = new RootFolder(@"L:\");
            var file = new TestFile("file.txt", root, 1);
            var other = new TestFile("other.txt", root, 1);

            Assert.ThrowsExactly<ArgumentException>(() => file.AddAlternateStream(other));
        }

        [TestMethod]
        [DataRow(@"folder\file.txt:Zone.Identifier", @"folder\file.txt", "Zone.Identifier")]
        [DataRow(@"[SYSTEM]\$Secure:$SDS", @"[SYSTEM]\$Secure", "$SDS")]
        [DataRow(@":rootstream", "", "rootstream")]
        public void SplitAltStreamPath_SplitsAtTheLastColon(string path, string host, string stream)
        {
            Assert.AreEqual((host, stream), ArchiveEntry.SplitAltStreamPath(path));
        }
    }
}
