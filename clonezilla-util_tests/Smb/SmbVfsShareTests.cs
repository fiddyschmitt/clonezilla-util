using LibSmb;
using libSmbMount;
using libVFS.Files;
using libVFS.Folders;

namespace clonezilla_util_tests.Smb
{
    // The tree (libVFS) as the SMB server's file system: what the server is told of an entry is what the tree holds,
    // a stream opens by name, an open reads through the tree's own file handle, and nothing can be changed.
    [TestClass]
    public class SmbVfsShareTests
    {
        //a file with a stream of its own per open, as the files of a mounted partition have
        sealed class TestFile(string name, Folder? parent, byte[] content) : FileEntry(name, parent)
        {
            public int Opens;

            public override Stream GetStream()
            {
                Interlocked.Increment(ref Opens);
                return new MemoryStream(content, writable: false);
            }

            public TestFile WithLength()
            {
                Length = content.Length;
                return this;
            }
        }

        static byte[] Bytes(int length, int seed) => Enumerable.Range(0, length).Select(i => (byte)(i * 7 + seed)).ToArray();

        static readonly DateTime Written = new(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);

        static (SmbVfsShare Share, RootFolder Root, TestFile File) NewShare()
        {
            var root = new RootFolder(@"L:\");
            var dir = new Folder("dir", root) { Modified = Written, Created = Written.AddDays(-1) };
            var file = new TestFile("File.txt", dir, Bytes(100_000, 1)) { Modified = Written, Created = Written.AddDays(-2) }.WithLength();
            file.AddAlternateStream(new TestFile("Zone.Identifier", null, Bytes(26, 2)).WithLength());
            dir.AddAlternateStream(new TestFile("meta", null, Bytes(5, 3)).WithLength());
            _ = new TestFile("image.img", root, Bytes(10, 4)) { ReadOnly = true }.WithLength();
            _ = new UnlistedFolder("sentinel", root);
            return (new SmbVfsShare(root), root, file);
        }

        static SmbEntry? Stat(SmbVfsShare share, string path) => share.StatAsync(path, CancellationToken.None).AsTask().Result;

        static List<SmbEntry> List(SmbVfsShare share, string path) => share.ListAsync(path, CancellationToken.None).ToBlockingEnumerable().ToList();

        [TestMethod]
        public void Stat_SaysWhatTheTreeHolds()
        {
            var (share, _, _) = NewShare();

            var root = Stat(share, "")!;
            Assert.IsTrue(root.IsDirectory, "the share's root");

            var file = Stat(share, "dir/File.txt")!;
            Assert.AreEqual("File.txt", file.Name);
            Assert.IsFalse(file.IsDirectory);
            Assert.AreEqual(100_000, file.Length);
            Assert.AreEqual(new DateTimeOffset(Written), file.Modified);
            Assert.AreEqual(new DateTimeOffset(Written.AddDays(-2)), file.Created);
            Assert.IsFalse(file.ReadOnly);

            Assert.AreEqual("File.txt", Stat(share, "DIR/file.TXT")!.Name, "found whatever its case, and named as it is spelt");
            Assert.IsTrue(Stat(share, "image.img")!.ReadOnly, "a file that is read-only itself");
            Assert.IsNull(Stat(share, "dir/nosuch.txt"));
            Assert.IsNull(Stat(share, "nosuch/File.txt"));
            Assert.IsNull(Stat(share, "dir/File.txt/below"), "a file is no folder");
        }

        //a time the tree does not have is the server's "no time", not an exception from a date before 1601
        [TestMethod]
        public void ATimeTheTreeDoesNotHave_IsNoTime()
        {
            var root = new RootFolder(@"L:\");
            _ = new Folder("synthesised", root);

            var entry = Stat(new SmbVfsShare(root), "synthesised")!;
            Assert.AreEqual(default, entry.Modified);
            Assert.AreEqual(default(DateTimeOffset), entry.Created);
        }

        [TestMethod]
        public void List_ShowsAFoldersChildren_NotWhatIsUnlisted_NorStreams()
        {
            var (share, _, _) = NewShare();

            CollectionAssert.AreEquivalent(new[] { "dir", "image.img" }, List(share, "").Select(entry => entry.Name).ToList(), "the sentinel is unlisted");
            CollectionAssert.AreEquivalent(new[] { "File.txt" }, List(share, "dir").Select(entry => entry.Name).ToList(), "a stream is no child of a folder, and \".\" and \"..\" are the server's to list");
            Assert.IsNotNull(Stat(share, "sentinel"), "what is unlisted still answers by its exact path");

            Assert.AreEqual(SmbFileSystemError.NotFound, Assert.ThrowsExactly<SmbFileSystemException>(() => List(share, "nosuch")).Error);
            Assert.AreEqual(SmbFileSystemError.NotADirectory, Assert.ThrowsExactly<SmbFileSystemException>(() => List(share, "image.img")).Error);
        }

        //as Windows addresses one: "file:stream", "file:stream:$DATA", and "file::$DATA" for the file itself
        [TestMethod]
        public void AStream_OpensByName()
        {
            var (share, _, _) = NewShare();

            Assert.AreEqual(26, Stat(share, "dir/File.txt:Zone.Identifier")!.Length);
            Assert.AreEqual(26, Stat(share, "dir/file.txt:zone.identifier:$DATA")!.Length);
            Assert.AreEqual(100_000, Stat(share, "dir/File.txt::$DATA")!.Length);
            Assert.AreEqual(5, Stat(share, "dir:meta")!.Length, "a folder's stream");
            Assert.IsFalse(Stat(share, "dir:meta")!.IsDirectory, "a folder's stream is a file");
            Assert.IsNull(Stat(share, "dir/File.txt:nosuch"));

            using var open = new Open(share, "dir/File.txt:Zone.Identifier");
            CollectionAssert.AreEqual(Bytes(26, 2), open.Read(0, 100));
        }

        [TestMethod]
        public void AnOpen_ReadsTheFile_NeverPastItsEnd()
        {
            var (share, _, file) = NewShare();
            var content = Bytes(100_000, 1);

            using (var open = new Open(share, "dir/File.txt"))
            {
                Assert.AreEqual(100_000, open.File.Length);
                CollectionAssert.AreEqual(content[..65536], open.Read(0, 65536), "from the start");
                CollectionAssert.AreEqual(content[65536..], open.Read(65536, 65536), "to the end: as many as the file has left");
                CollectionAssert.AreEqual(content[1234..5678], open.Read(1234, 5678 - 1234), "anywhere");
                Assert.AreEqual(0, open.Read(100_000, 10).Length, "at the end");
                Assert.AreEqual(0, open.Read(200_000, 10).Length, "past the end");
            }

            //reading into the middle of a larger array, as the server does (the data goes straight into its reply)
            using (var open = new Open(share, "dir/File.txt"))
            {
                var reply = new byte[300];
                Array.Fill(reply, (byte)0xEE);
                var read = open.File.ReadAsync(10, reply.AsMemory(100, 50), CancellationToken.None).AsTask().Result;
                Assert.AreEqual(50, read);
                CollectionAssert.AreEqual(content[10..60], reply[100..150]);
                Assert.IsTrue(reply[..100].All(b => b == 0xEE) && reply[150..].All(b => b == 0xEE), "wrote outside the memory it was given");
            }

            Assert.AreEqual(2, file.Opens, "one stream per open");
        }

        //a stream longer than its entry says (an image padded past the partition) is served to the entry's length only
        [TestMethod]
        public void AnOpen_ServesTheEntrysLength_NotTheStreams()
        {
            var root = new RootFolder(@"L:\");
            var shared = new StreamBackedFileEntry("sda1.img", root, new MemoryStream(Bytes(1000, 9))) { Length = 600 };
            var share = new SmbVfsShare(root);

            using var first = new Open(share, "sda1.img");
            using var second = new Open(share, "sda1.img");
            CollectionAssert.AreEqual(Bytes(1000, 9)[500..600], first.Read(500, 400), "cut at the entry's length");
            CollectionAssert.AreEqual(Bytes(1000, 9)[..100], second.Read(0, 100), "a second open of the one shared stream");
            Assert.AreSame(shared.GetStream(), shared.GetStream(), "one stream for every open");
        }

        [TestMethod]
        public void NothingCanBeChanged()
        {
            var (share, _, _) = NewShare();
            var none = CancellationToken.None;

            void Refused(Action change, string what) =>
                Assert.AreEqual(SmbFileSystemError.ReadOnly, Assert.ThrowsExactly<SmbFileSystemException>(change, what).Error, what);

            Refused(() => share.OpenAsync("dir/File.txt", SmbOpenMode.Write, none).AsTask().Wait(), "an open for writing");
            Refused(() => share.OpenAsync("dir/new.txt", SmbOpenMode.Create, none).AsTask().Wait(), "a create");
            Refused(() => share.CreateDirectoryAsync("newdir", none).AsTask().Wait(), "a new folder");
            Refused(() => share.DeleteAsync("dir/File.txt", none).AsTask().Wait(), "a delete");
            Refused(() => share.RenameAsync("dir/File.txt", "dir/other.txt", false, none).AsTask().Wait(), "a rename");
            Refused(() => share.SetTimesAsync("dir/File.txt", null, DateTimeOffset.Now, none).AsTask().Wait(), "a change of times");

            using var open = new Open(share, "dir/File.txt");
            Refused(() => open.File.WriteAsync(0, new byte[1], none).AsTask().Wait(), "a write");
            Refused(() => open.File.SetLengthAsync(0, none).AsTask().Wait(), "a truncation");

            Assert.AreEqual(SmbFileSystemError.NotFound, Assert.ThrowsExactly<SmbFileSystemException>(() => share.OpenAsync("dir/nosuch.txt", SmbOpenMode.Read, none).AsTask().Wait()).Error);
            Assert.AreEqual(SmbFileSystemError.IsADirectory, Assert.ThrowsExactly<SmbFileSystemException>(() => share.OpenAsync("dir", SmbOpenMode.Read, none).AsTask().Wait()).Error);
        }

        //the volume is ten times its files, as every provider says it is
        [TestMethod]
        public void TheVolume_IsTenTimesItsFiles()
        {
            var (share, _, _) = NewShare();

            var space = share.GetSpaceAsync(CancellationToken.None).AsTask().Result!.Value;
            const long files = 100_000 + 10;   //streams are no part of a volume's files
            Assert.AreEqual(files * 10, space.TotalBytes);
            Assert.AreEqual(files * 9, space.FreeBytes);
        }

        sealed class Open(SmbVfsShare share, string path) : IDisposable
        {
            public ISmbFile File { get; } = share.OpenAsync(path, SmbOpenMode.Read, CancellationToken.None).AsTask().Result;

            public byte[] Read(long offset, int count)
            {
                var buffer = new byte[count];
                var read = File.ReadAsync(offset, buffer, CancellationToken.None).AsTask().Result;
                return buffer[..read];
            }

            public void Dispose() => File.DisposeAsync().AsTask().Wait();
        }
    }
}
