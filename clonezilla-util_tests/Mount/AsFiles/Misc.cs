using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using static clonezilla_util_tests.Mount.TestUtility;

namespace clonezilla_util_tests.Mount.AsFiles
{
    public abstract class Misc(MountProvider provider) : MountTests(provider)
    {
        [TestMethod]
        public void MultipleContainers_MultiplePartitions()
        {
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-07-17-16-img_pb-devops1_gz" "E:\clonezilla-util-test resources\drive images\ddrescue backups (even includes deleted)\2021-12-28_pb-devops1_sda1.img.zst" -p sda1 sdb1 partition0 """,
                [
                    new FileDetails(@"2022-07-17-16-img_pb-devops1_gz\sda1\Recovery\Logs\Reload.xml", "f5a6df3c8f1ad69766afee3a25f7e376"),
                    new FileDetails(@"2022-07-17-16-img_pb-devops1_gz\sdb1\Kingsley\Prototype 1\Temp\Images\logo.jpg", "0217ff1926ec5f82e1a120676eff70c3"),

                    new FileDetails(@"2021-12-28_pb-devops1_sda1.img\Recovery\WindowsRE\ReAgent.xml", "464bd66c6443e55b791f16cb6bc28c2e")
                ]);
        }

        //NTFS alternate data streams are served the way Windows serves them: absent from folder listings, listed by
        //FindFirstStreamW (dir /r), opened as "file:stream" or "file:stream:$DATA", with "file::$DATA" the file itself.
        //"$Secure:$SDS" used to be listed as a file no program could open. Every NTFS volume has it.
        [TestMethod]
        public void AlternateDataStreams_ServedAsStreams()
        {
            WhileMounted(
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-06-27-20-img_small_drive-uncompressed" """,
                mount =>
                {
                    var secure = mount.PathTo(@"sda1\[SYSTEM]\$Secure");

                    var names = Directory.GetFileSystemEntries(mount.PathTo(@"sda1\[SYSTEM]")).Select(Path.GetFileName).ToList();
                    CollectionAssert.Contains(names, "$Secure");
                    Assert.IsFalse(names.Any(name => name!.Contains(':')), "a stream is listed as a file");

                    var sds = File.ReadAllBytes(secure + ":$SDS");
                    Assert.IsTrue(sds.Any(b => b != 0), "the stream has content");

                    if (Provider.ListsAlternateStreams())
                    {
                        var streams = FindStreams(secure);
                        CollectionAssert.AreEquivalent(new[] { "::$DATA", ":$SDS:$DATA" }, streams.Keys.ToArray(), "dir /r lists the file's own data and its stream");
                        Assert.AreEqual(streams[":$SDS:$DATA"], sds.LongLength, "the stream reads back at its listed size");
                    }
                    else
                    {
                        //the provider opens a stream by name but cannot list a file's streams (MountProviders.ListsAlternateStreams)
                        Assert.ThrowsExactly<IOException>(() => FindStreams(secure), "the file's streams were listed after all");
                    }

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
            WhileMounted(
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-06-27-20-img_small_drive-uncompressed" """,
                mount =>
                {
                    var file = mount.PathTo(@"sda1\sda1.txt");

                    Assert.AreEqual(FileAttributes.Normal, File.GetAttributes(file), "a file, by path");
                    using (var handle = File.OpenHandle(file))
                    {
                        Assert.AreEqual(FileAttributes.Normal, File.GetAttributes(handle), "a file, by handle");
                    }
                    Assert.AreEqual(FileAttributes.Normal, File.GetAttributes(mount.PathTo(@"sda1\[SYSTEM]\$Secure:$SDS")), "a stream");
                    Assert.AreEqual(FileAttributes.Directory, File.GetAttributes(mount.PathTo(@"sda1\[SYSTEM]")), "a folder, by path");

                    var listed = new System.IO.Enumeration.FileSystemEnumerable<(string Name, FileAttributes Attributes)>(
                        mount.PathTo(@"sda1"), (ref System.IO.Enumeration.FileSystemEntry entry) => (entry.FileName.ToString(), entry.Attributes)).ToList();
                    CollectionAssert.Contains(listed, ("sda1.txt", FileAttributes.Normal), "a file, listed");
                    CollectionAssert.Contains(listed, ("[SYSTEM]", FileAttributes.Directory), "a folder, listed");
                });
        }

        //A program may hold many files and folders open at once: .NET's recursive listing (Directory.EnumerateFiles with
        //SearchOption.AllDirectories) opens every folder inside a folder before it reads any of them, and a Windows
        //partition's Windows\WinSxS holds over 19,000. No provider limits them. LibSmb 0.3.0 held 16,384 opens for a
        //connection, a folder's among them, and refused the next with "insufficient system resources": that failed the
        //golden quartet's walk of a Windows partition over SMB. From 0.4.0 it counts only the files it holds open in
        //its file system, 16,384 unless told otherwise, and the mount tells it not to limit those (SmbMountProvider).
        //So more of each kind than that are held here, a folder opened as that listing opens one.
        [TestMethod]
        public void ManyOpensAtOnce()
        {
            const int OfEach = 17_000;

            WhileMounted(
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-06-27-20-img_small_drive-uncompressed" """,
                mount =>
                {
                    var file = mount.PathTo(@"sda1\sda1.txt");
                    var folder = mount.PathTo(@"sda1\[SYSTEM]");
                    var held = new System.Collections.Concurrent.ConcurrentBag<SafeFileHandle>();
                    try
                    {
                        try
                        {
                            Parallel.For(0, OfEach, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ =>
                            {
                                held.Add(File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                                held.Add(OpenFolder(folder));
                            });
                        }
                        catch (AggregateException ex)
                        {
                            Assert.Fail($"an open was refused with {held.Count:N0} held: {ex.InnerExceptions[0].Message}");
                        }

                        Assert.AreEqual(2 * OfEach, held.Count, "the opens held at once");
                    }
                    finally
                    {
                        foreach (var handle in held) handle.Dispose();
                    }

                    using var again = File.OpenHandle(file);
                    Assert.IsFalse(again.IsInvalid, "the file does not open after the others were closed");
                });
        }

        //a folder's handle, as a program that lists it holds one: FILE_LIST_DIRECTORY, with FILE_FLAG_BACKUP_SEMANTICS,
        //which a folder needs to be opened at all
        static SafeFileHandle OpenFolder(string path)
        {
            const uint FileListDirectory = 0x0001;
            const uint FileFlagBackupSemantics = 0x02000000;

            var handle = CreateFileW(path, FileListDirectory, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, FileFlagBackupSemantics, IntPtr.Zero);
            if (handle.IsInvalid) throw new IOException($"CreateFileW failed for {path}: {new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message}");
            return handle;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, FileShare shareMode, IntPtr securityAttributes, FileMode creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [TestMethod]
        public void LastestClonezilla_2022_06_29()
        {
            ConfirmFilesExist(
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-06-27-20-img_small_drive" """,
                [
                    new FileDetails(@"sda1\sda1.txt", "c3f38733914d360530455ba3b4073868"),
                ]);
        }
    }

    [TestClass, DoNotParallelize] public class Misc_Dokan() : Misc(MountProvider.Dokan);
    [TestClass, DoNotParallelize] public class Misc_Smb() : Misc(MountProvider.Smb);
}
