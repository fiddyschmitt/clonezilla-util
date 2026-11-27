using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using static clonezilla_util_tests.Mount.TestUtility;

namespace clonezilla_util_tests.Mount.AsFiles
{
    [TestClass]
    [DoNotParallelize]
    public class Misc
    {
        [TestMethod]
        public void MultipleContainers_MultiplePartitions()
        {
            ConfirmFilesExist(
                Main.ExeUnderTest,
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-07-17-16-img_pb-devops1_gz" "E:\clonezilla-util-test resources\drive images\ddrescue backups (even includes deleted)\2021-12-28_pb-devops1_sda1.img.zst" -p sda1 sdb1 partition0 --mount L:\ """,
                [
                    new FileDetails(@"L:\2022-07-17-16-img_pb-devops1_gz\sda1\Recovery\Logs\Reload.xml", "f5a6df3c8f1ad69766afee3a25f7e376"),
                    new FileDetails(@"L:\2022-07-17-16-img_pb-devops1_gz\sdb1\Kingsley\Prototype 1\Temp\Images\logo.jpg", "0217ff1926ec5f82e1a120676eff70c3"),

                    new FileDetails(@"L:\2021-12-28_pb-devops1_sda1.img\Recovery\WindowsRE\ReAgent.xml", "464bd66c6443e55b791f16cb6bc28c2e")
                ]);
        }

        //NTFS alternate data streams are served the way Windows serves them: absent from folder listings, listed by
        //FindFirstStreamW (dir /r), opened as "file:stream" or "file:stream:$DATA", with "file::$DATA" the file itself.
        //"$Secure:$SDS" used to be listed as a file no program could open. Every NTFS volume has it.
        [TestMethod]
        public void AlternateDataStreams_ServedAsStreams()
        {
            const string secure = @"L:\sda1\[SYSTEM]\$Secure";

            TestUtility.WhileMounted(
                Main.ExeUnderTest,
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-06-27-20-img_small_drive-uncompressed" -m L:\ """,
                @"L:\",
                _ =>
                {
                    var names = Directory.GetFileSystemEntries(@"L:\sda1\[SYSTEM]").Select(Path.GetFileName).ToList();
                    CollectionAssert.Contains(names, "$Secure");
                    Assert.IsFalse(names.Any(name => name!.Contains(':')), "a stream is listed as a file");

                    var streams = FindStreams(secure);
                    CollectionAssert.AreEquivalent(new[] { "::$DATA", ":$SDS:$DATA" }, streams.Keys.ToArray(), "dir /r lists the file's own data and its stream");

                    var sds = File.ReadAllBytes(secure + ":$SDS");
                    Assert.AreEqual(streams[":$SDS:$DATA"], sds.LongLength, "the stream reads back at its listed size");
                    Assert.IsTrue(sds.Any(b => b != 0), "the stream has content");
                    CollectionAssert.AreEqual(sds, File.ReadAllBytes(secure + ":$sds:$DATA"), "the name is case-insensitive and the type may be named");
                    Assert.AreEqual(0, File.ReadAllBytes(secure + "::$DATA").Length, "::$DATA is the file's own (empty) data");
                    Assert.ThrowsExactly<FileNotFoundException>(() => File.ReadAllBytes(secure + ":nosuch"));
                });
        }

        //FindFirstStreamW's listing of a file or folder: stream name ("::$DATA", ":name:$DATA") -> size
        static Dictionary<string, long> FindStreams(string path)
        {
            var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var find = FindFirstStreamW(path, 0, out var data, 0);
            if (find == new IntPtr(-1)) throw new IOException($"FindFirstStreamW failed for {path}: {Marshal.GetLastWin32Error()}");
            try
            {
                do { result[data.StreamName] = data.StreamSize; } while (FindNextStreamW(find, out data));
            }
            finally
            {
                FindClose(find);
            }
            return result;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Win32FindStreamData
        {
            public long StreamSize;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] public string StreamName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindFirstStreamW(string fileName, int infoLevel, out Win32FindStreamData data, int flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern bool FindNextStreamW(IntPtr find, out Win32FindStreamData data);

        [DllImport("kernel32.dll")]
        static extern bool FindClose(IntPtr find);

        //Files are served as FILE_ATTRIBUTE_NORMAL and folders as FILE_ATTRIBUTE_DIRECTORY: asked by path, by an open handle
        //(FileBasicInfo, which Python 3.12+'s os.path.isfile falls back to on this mount) and in a folder listing. Files used
        //to be served with attributes 0, which Python doesn't count as a file.
        [TestMethod]
        public void Attributes_FilesAreNormal_FoldersAreDirectories()
        {
            TestUtility.WhileMounted(
                Main.ExeUnderTest,
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-06-27-20-img_small_drive-uncompressed" -m L:\ """,
                @"L:\",
                _ =>
                {
                    const string file = @"L:\sda1\sda1.txt";

                    Assert.AreEqual(FileAttributes.Normal, File.GetAttributes(file), "a file, by path");
                    using (var handle = File.OpenHandle(file))
                    {
                        Assert.AreEqual(FileAttributes.Normal, File.GetAttributes(handle), "a file, by handle");
                    }
                    Assert.AreEqual(FileAttributes.Normal, File.GetAttributes(@"L:\sda1\[SYSTEM]\$Secure:$SDS"), "a stream");
                    Assert.AreEqual(FileAttributes.Directory, File.GetAttributes(@"L:\sda1\[SYSTEM]"), "a folder, by path");

                    var listed = new System.IO.Enumeration.FileSystemEnumerable<(string Name, FileAttributes Attributes)>(
                        @"L:\sda1", (ref System.IO.Enumeration.FileSystemEntry entry) => (entry.FileName.ToString(), entry.Attributes)).ToList();
                    CollectionAssert.Contains(listed, ("sda1.txt", FileAttributes.Normal), "a file, listed");
                    CollectionAssert.Contains(listed, ("[SYSTEM]", FileAttributes.Directory), "a folder, listed");
                });
        }

        [TestMethod]
        public void LastestClonezilla_2022_06_29()
        {
            ConfirmFilesExist(
                Main.ExeUnderTest,
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-06-27-20-img_small_drive" -m L:\ """,
                [
                    new FileDetails(@"L:\sda1\sda1.txt", "c3f38733914d360530455ba3b4073868"),
                ]);
        }
    }
}
