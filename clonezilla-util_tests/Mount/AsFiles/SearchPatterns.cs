using System.Runtime.InteropServices;

namespace clonezilla_util_tests.Mount.AsFiles
{
    // Directory searches with wildcards against a mounted drive. Win32's FindFirstFile hands the pattern to the file
    // system in NT form, rewriting '?' as '>', '*' before a '.' as '<', and a '.' before a wildcard as '"' (the DOS
    // wildcards); listings went empty for exactly those until the VFS matched with DokanIsNameInExpression (gh review F6).
    // .NET's Directory.GetFiles filters in managed code instead, so the searches here go through FindFirstFileW itself.
    public abstract class SearchPatterns(MountProvider provider) : MountTests(provider)
    {
        [TestMethod]
        public void WildcardSearches()
        {
            WhileMounted(
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-06-27-20-img_small_drive-uncompressed" """,
                mount =>
                {
                    var failures = new List<string>();
                    void Expect(string pattern, params string[] expected)
                    {
                        var found = Find(mount.PathTo(@"sda1\" + pattern));
                        if (!found.SetEquals(expected))
                        {
                            failures.Add($"'{pattern}': expected [{string.Join(", ", expected)}], found [{string.Join(", ", found)}]");
                        }
                    }

                    Expect("sda1.txt", "sda1.txt");
                    Expect("SDA1.TXT", "sda1.txt");        //case-insensitive, like NTFS
                    Expect("sda1.tx?", "sda1.txt");        //sent as "sda1.tx>"
                    Expect("sda?.txt", "sda1.txt");        //sent as "sda>.txt"
                    //Win32 writes a '.' that comes before a wildcard as '"' (a '.', or the end of the name): these are sent
                    //as sda1">>>, sda1"* and <". A provider that takes the '"' for itself finds nothing for the first two,
                    //and everything for the third (MountProviders.MatchesDosDotWildcard).
                    if (Provider.MatchesDosDotWildcard())
                    {
                        Expect("sda1.???", "sda1.txt");
                        Expect("sda1.*", "sda1.txt");
                        Expect("*.", "[SYSTEM]");              //the names with no extension
                    }
                    else
                    {
                        Expect("sda1.???");
                        Expect("sda1.*");
                        Expect("*.", "[SYSTEM]", "sda1.txt");
                    }
                    Expect("*.txt", "sda1.txt");           //sent as "<.txt"
                    Expect("s*1.t*", "sda1.txt");
                    Expect("sda1.tx?x");                   //one character too many
                    Expect("*.xyz");

                    Assert.AreEqual(0, failures.Count, "searches that returned the wrong entries:" + Environment.NewLine + string.Join(Environment.NewLine, failures));
                });
        }

        //A program that lists a folder is given "." (the folder) and ".." (its parent) too, in every folder but a
        //volume's root, as on any Windows volume: so the listing of an empty folder starts, and holds those two.
        //Dokan's library adds them. The SMB server lists what the share gives it, and the share gave neither: an empty
        //folder's listing held nothing, which FindFirstFileW reports as "file not found", and Python's os.scandir
        //(shutil.copytree with it) failed at the first empty folder, of which a Windows partition has thousands.
        //SmbVfsShare.ListAsync gives them now.
        [TestMethod]
        public void DotEntries_InEveryFolderButTheRoot()
        {
            WhileMounted(
                """mount --input "E:\clonezilla-util-test resources\clonezilla images\2022-07-17-16-img_pb-devops1_gz" -p sda1 """,
                mount =>
                {
                    //a folder NTFS keeps for itself, with nothing in it
                    const string Empty = @"[SYSTEM]\$Extend\$Deleted";
                    CollectionAssert.AreEquivalent(new[] { ".", ".." }, List(mount.PathTo(Empty + @"\*")), "the listing of an empty folder");
                    Assert.AreEqual(0, Directory.GetFileSystemEntries(mount.PathTo(Empty)).Length, "an empty folder, as .NET lists it");

                    CollectionAssert.AreEquivalent(new[] { ".", "..", "Reload.xml" }, List(mount.PathTo(@"Recovery\Logs\*")), "the listing of a folder with a file in it");
                    CollectionAssert.AreEquivalent(new[] { "Reload.xml" }, List(mount.PathTo(@"Recovery\Logs\*.xml")), "a search for names they do not match");

                    var root = List(mount.PathTo("*"));
                    CollectionAssert.Contains(root, "Recovery", "the listing of the mount's root");
                    Assert.IsFalse(root.Contains(".") || root.Contains(".."), "the mount's root lists itself or a parent, which a volume's root does not");
                });
        }

        //the names FindFirstFileW/FindNextFileW return for `pattern` ("." and ".." left out), case-insensitively
        static HashSet<string> Find(string pattern)
            => new(List(pattern).Where(name => name is not "." and not ".."), StringComparer.OrdinalIgnoreCase);

        //every name FindFirstFileW/FindNextFileW return for `pattern`, as they come; none when it finds nothing
        static List<string> List(string pattern)
        {
            var names = new List<string>();
            var handle = FindFirstFileW(pattern, out var data);
            if (handle == InvalidHandleValue)
            {
                var error = Marshal.GetLastWin32Error();
                if (error is ErrorFileNotFound or ErrorNoMoreFiles) return names;
                throw new System.ComponentModel.Win32Exception(error, $"FindFirstFileW(\"{pattern}\") failed");
            }

            try
            {
                do
                {
                    names.Add(data.cFileName);
                } while (FindNextFileW(handle, out data));
            }
            finally
            {
                FindClose(handle);
            }
            return names;
        }

        const int ErrorFileNotFound = 2;
        const int ErrorNoMoreFiles = 18;
        static readonly IntPtr InvalidHandleValue = new(-1);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct Win32FindData
        {
            public uint dwFileAttributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftCreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME ftLastWriteTime;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint dwReserved0;
            public uint dwReserved1;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string cFileName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string cAlternateFileName;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr FindFirstFileW(string lpFileName, out Win32FindData lpFindFileData);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool FindNextFileW(IntPtr hFindFile, out Win32FindData lpFindFileData);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool FindClose(IntPtr hFindFile);
    }

    [TestClass, DoNotParallelize] public class SearchPatterns_Dokan() : SearchPatterns(MountProvider.Dokan);
    [TestClass, DoNotParallelize] public class SearchPatterns_Smb() : SearchPatterns(MountProvider.Smb);
}
