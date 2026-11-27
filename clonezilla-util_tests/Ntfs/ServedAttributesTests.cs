using libDokan.VFS.Files;
using libDokan.VFS.Folders;

namespace clonezilla_util_tests.Ntfs
{
    // A file is served as FILE_ATTRIBUTE_NORMAL, which is how NTFS and FAT report a file with no other attributes, and a
    // folder as FILE_ATTRIBUTE_DIRECTORY. Files used to be served with attributes 0, and Python 3.12+ counts a path as a
    // file only if its attributes aren't 0, so os.path.isfile and pathlib's is_file() were False for every file on the
    // mount. The mount still exposes none of the attributes stored in the image (hidden, system, archive...).
    [TestClass]
    public class ServedAttributesTests
    {
        sealed class TestFile : FileEntry
        {
            public TestFile(string name, Folder? parent, long length) : base(name, parent) => Length = length;
            public override Stream GetStream() => new MemoryStream(new byte[Length]);
        }

        [TestMethod]
        [DataRow(10L)]
        [DataRow(0L)]
        public void AFile_IsNormal(long length)
        {
            var root = new RootFolder(@"L:\");
            var file = new TestFile("file.txt", new Folder("dir", root), length);

            Assert.AreEqual(FileAttributes.Normal, file.ToFileInformation().Attributes);
        }

        //NORMAL is valid only alone, so a file served read-only (a partition served as an image file) is just that
        [TestMethod]
        public void AReadOnlyFile_IsOnlyReadOnly()
        {
            var root = new RootFolder(@"L:\");
            var image = new TestFile("sda1.img", root, 10) { ReadOnly = true };

            Assert.AreEqual(FileAttributes.ReadOnly, image.ToFileInformation().Attributes);
        }

        [TestMethod]
        public void AFolder_IsADirectory()
        {
            var root = new RootFolder(@"L:\");
            var dir = new Folder("dir", root);

            Assert.AreEqual(FileAttributes.Directory, dir.ToFileInformation().Attributes);
            Assert.AreEqual(FileAttributes.Directory, root.ToFileInformation().Attributes);
        }

        //NTFS reports a stream with its host's attributes less DIRECTORY: a folder's stream is a file, not a folder
        [TestMethod]
        public void AStream_IsNormal_AFoldersToo()
        {
            var root = new RootFolder(@"L:\");
            var dir = new Folder("dir", root);
            var file = new TestFile("file.txt", dir, 10);
            var fileStream = new TestFile("Zone.Identifier", null, 3);
            file.AddAlternateStream(fileStream);
            var folderStream = new TestFile("meta", null, 5);
            dir.AddAlternateStream(folderStream);

            Assert.AreEqual(FileAttributes.Normal, root.GetEntryFromPath(@"\dir\file.txt:Zone.Identifier")!.ToFileInformation().Attributes);
            Assert.AreEqual(FileAttributes.Normal, root.GetEntryFromPath(@"\dir:meta")!.ToFileInformation().Attributes);
        }
    }
}
