using lib7Zip;

namespace clonezilla_util_tests.Ntfs
{
    //Paths inside an archive split only at separators. .NET's Path methods read a leading "X:" as a drive, so a Linux file
    //named "a:b:c" was listed without its partition and served as "b:c" in a made-up folder.
    [TestClass]
    public class ArchivePathTests
    {
        [TestMethod]
        [DataRow("a:b:c", "", "a:b:c")]
        [DataRow(@"c:\file.txt", "c:", "file.txt")]
        [DataRow(@"dir:with:colons\inner.txt", "dir:with:colons", "inner.txt")]
        [DataRow(@"Windows\System32\notepad.exe", @"Windows\System32", "notepad.exe")]
        [DataRow("top.txt", "", "top.txt")]
        [DataRow("dir/sub/f.txt", "dir/sub", "f.txt")]
        public void Split(string path, string expectedFolder, string expectedName)
        {
            Assert.AreEqual(expectedFolder, ArchivePath.GetDirectoryName(path));
            Assert.AreEqual(expectedName, ArchivePath.GetFileName(path));
        }

        [TestMethod]
        public void Join()
        {
            Assert.AreEqual(@"image\sda4\a:b:c", ArchivePath.Join("image", "sda4", "a:b:c"));
            Assert.AreEqual(@"image\sda4\c:\file.txt", ArchivePath.Join("image", "sda4", @"c:\file.txt"));
            Assert.AreEqual(@"image\sda1", ArchivePath.Join("image", "sda1", ""));
        }
    }
}
