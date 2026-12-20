using libDokan;
using libSmbMount;
using libVFS;
using libVFS.Files;
using libVFS.Folders;

namespace clonezilla_util_tests.Ntfs
{
    // A file is served as FILE_ATTRIBUTE_NORMAL, which is how NTFS and FAT report a file with no other attributes, and a
    // folder as FILE_ATTRIBUTE_DIRECTORY. Files used to be served with attributes 0, and Python 3.12+ counts a path as a
    // file only if its attributes aren't 0, so os.path.isfile and pathlib's is_file() were False for every file on the
    // mount. The mount still exposes none of the attributes stored in the image (hidden, system, archive...).
    //
    // The attributes are the tree's own (libVFS), and each mount provider serves them as they are: checked here for the
    // structure each provider answers its clients with.
    public abstract class ServedAttributesTests(MountProvider provider)
    {
        sealed class TestFile : FileEntry
        {
            public TestFile(string name, Folder? parent, long length) : base(name, parent) => Length = length;
            public override Stream GetStream() => new MemoryStream(new byte[Length]);
        }

        //What the provider tells its clients an entry's attributes are. Dokan answers with the entry's FileInformation.
        //The SMB server takes them from the entry's SmbEntry: a directory is DIRECTORY, a file that is read-only itself
        //READONLY, any other file NORMAL (LibSmb's rule).
        FileAttributes Served(FileSystemEntry entry)
        {
            if (provider == MountProvider.Dokan) return DokanVFS.ToFileInformation(entry).Attributes;

            var served = SmbVfsShare.ToSmbEntry(entry);
            return served.IsDirectory ? FileAttributes.Directory : served.ReadOnly ? FileAttributes.ReadOnly : FileAttributes.Normal;
        }

        void AssertServedAs(FileAttributes expected, FileSystemEntry entry)
        {
            Assert.AreEqual(expected, entry.Attributes, "the tree's own attributes");
            Assert.AreEqual(expected, Served(entry), $"as {provider} serves them");
        }

        [TestMethod]
        [DataRow(10L)]
        [DataRow(0L)]
        public void AFile_IsNormal(long length)
        {
            var root = new RootFolder(@"L:\");
            var file = new TestFile("file.txt", new Folder("dir", root), length);

            AssertServedAs(FileAttributes.Normal, file);
        }

        //NORMAL is valid only alone, so a file served read-only (a partition served as an image file) is just that
        [TestMethod]
        public void AReadOnlyFile_IsOnlyReadOnly()
        {
            var root = new RootFolder(@"L:\");
            var image = new TestFile("sda1.img", root, 10) { ReadOnly = true };

            AssertServedAs(FileAttributes.ReadOnly, image);
        }

        [TestMethod]
        public void AFolder_IsADirectory()
        {
            var root = new RootFolder(@"L:\");
            var dir = new Folder("dir", root);

            AssertServedAs(FileAttributes.Directory, dir);
            AssertServedAs(FileAttributes.Directory, root);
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

            AssertServedAs(FileAttributes.Normal, root.GetEntryFromPath(@"\dir\file.txt:Zone.Identifier")!);
            AssertServedAs(FileAttributes.Normal, root.GetEntryFromPath(@"\dir:meta")!);
        }
    }

    [TestClass] public class ServedAttributesTests_Dokan() : ServedAttributesTests(MountProvider.Dokan);
    [TestClass] public class ServedAttributesTests_Smb() : ServedAttributesTests(MountProvider.Smb);
}
