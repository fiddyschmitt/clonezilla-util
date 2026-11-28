using libClonezilla.Extractors;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace clonezilla_util_tests.Ntfs
{
    /// <summary>
    /// The NTFS features image: a disk made for these tests in a Windows 11 VM (build 28000) and saved by Clonezilla 3.3.3
    /// (zstd). Its README says how it was made. Before the disk was imaged, Windows recorded what it reads for every file,
    /// folder and stream (the manifests in NtfsFeaturesImage\), so these tests hold list, mount and extract to Windows' own
    /// reading.
    /// <list type="bullet">
    /// <item>sda2: WOF-compressed files in all four algorithms (partial, raw and single chunks; real PE files; hard links;
    /// one file with 151 names, whose reparse point sits in an MFT extension record; one with a stream of its own; one
    /// over 4 GiB, so its chunk table has 8-byte entries), streams on files, a folder and the root, NTFS-compressed,
    /// sparse and hard-linked files, event logs, and cloud placeholders: online-only, freed, partly freed, downloaded and
    /// empty.</item>
    /// <item>sda3: a volume still mounted when the VM was powered off, so its $LogFile isn't marked clean.</item>
    /// <item>sda4: ext4, with ':' in file and folder names.</item>
    /// </list>
    /// </summary>
    [TestClass]
    [DoNotParallelize]
    public class NtfsFeaturesImageTests : ExeTestBase
    {
        public const string Image = @"E:\clonezilla-util-test resources\clonezilla images\2026-11-28-09-img_ntfs_features_zst";
        static readonly string ImageName = Path.GetFileName(Image);
        static readonly string[] NtfsVolumes = ["sda2", "sda3"];
        const int TimeoutMs = 60 * 60 * 1000;

        public sealed record StreamInfo(string Name, long Size, string? Sha256);

        /// <summary>One file or folder as Windows saw it. NotLocal: a cloud placeholder whose data isn't on the volume, so
        /// it has no hash.</summary>
        public sealed record Item(string Path, string Type, long Size, string? Wof, bool NotLocal, string? Sha256, StreamInfo[]? Streams)
        {
            public bool IsFolder => Type == "dir";

            /// <summary>Left out by list, extract and mount: a placeholder with data, none or only part of it local. An
            /// empty one has nothing to miss, so it's served.</summary>
            public bool Hidden => NotLocal && Size > 0;

            public string? ExpectedSha256 => Sha256 ?? (!IsFolder && Size == 0 ? EmptySha256 : null);
        }

        const string EmptySha256 = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

        //the manifest's names for WOF's algorithms (WofIsExternalFile's numbering), and lib7Zip's for the same
        static readonly string[] WofOrder = ["XPRESS4K", "LZX", "XPRESS8K", "XPRESS16K"];
        static readonly string[] WofNames = ["Xpress4K", "Lzx", "Xpress8K", "Xpress16K"];

        static string DataFile(string name) => Path.Combine(AppContext.BaseDirectory, "Ntfs", "NtfsFeaturesImage", name);

        static List<Item> Expected(string volume) =>
            JsonSerializer.Deserialize<List<Item>>(File.ReadAllText(DataFile($"{volume}.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        //sda4 (ext4): sha256sum's output, "<hash>  ./<path>"
        static List<(string Path, string Sha256)> ExpectedExt4() =>
            File.ReadAllLines(DataFile("sda4.sha256"))
                .Where(line => line.Length > 66)
                .Select(line => (Path: line[66..].StartsWith("./") ? line[68..].Replace('/', '\\') : line[66..].Replace('/', '\\'), Sha256: line[..64]))
                .ToList();

        //What 7-Zip lists that Windows' own view (the manifest) leaves out: NTFS's metafiles and Windows' own folders.
        static bool IsNtfsInternal(string path) =>
            path.StartsWith("[SYSTEM]", StringComparison.Ordinal)
            || path.StartsWith("System Volume Information", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase);

        //Every file, folder and stream Windows shows is listed, streams as "file:stream", and nothing else; online-only
        //placeholders and their streams are left out and counted. On ext4, ':' is just part of a name.
        [TestMethod, Timeout(TimeoutMs)]
        public void List_ShowsWhatWindowsShows()
        {
            var result = RunExe(["list", "--input", Image]).AssertSucceeded("list");
            var listed = result.Records().ToHashSet(StringComparer.Ordinal);

            foreach (var volume in NtfsVolumes)
            {
                var prefix = $@"{ImageName}\{volume}\";
                var expected = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in Expected(volume).Where(item => !item.Hidden))
                {
                    if (item.Path.Length > 0) expected.Add(prefix + item.Path);
                    foreach (var stream in item.Streams ?? []) expected.Add($"{prefix}{item.Path}:{stream.Name}");
                }
                var actual = listed.Where(path => path.StartsWith(prefix, StringComparison.Ordinal) && !IsNtfsInternal(path[prefix.Length..]))
                                   .ToHashSet(StringComparer.Ordinal);
                var missing = expected.Except(actual).Order().ToList();
                var extra = actual.Except(expected).Order().ToList();
                Assert.IsTrue(missing.Count == 0 && extra.Count == 0,
                    $"{volume}: {missing.Count} missing, {extra.Count} unexpected.\nMissing: {string.Join("\n", missing.Take(20))}\nUnexpected: {string.Join("\n", extra.Take(20))}");
            }

            Assert.IsFalse(listed.Any(path => path.Contains("WofCompressedData")), "WOF's own stream is listed");
            var hidden = Expected("sda2").Count(item => item.Hidden);
            Assert.AreEqual(5, hidden, "the image's placeholders whose data isn't all local");
            StringAssert.Contains(result.Stderr, $"[sda2] Left out {hidden} file(s)");

            foreach (var (path, _) in ExpectedExt4())
            {
                Assert.IsTrue(listed.Contains($@"{ImageName}\sda4\{path}"), $"sda4: {path} isn't listed");
            }
        }

        //Each file reads back as Windows read it, at its size; each stream is listed (dir /r) and reads back the same; online-
        //only placeholders aren't there; WOF's own stream stays hidden. ext4 names with ':' open by their literal names.
        [TestMethod, Timeout(TimeoutMs)]
        public void Mount_ReadsWhatWindowsReads()
        {
            Mount.TestUtility.WhileMounted(
                Main.ExeUnderTest,
                $"""mount --input "{Image}" -m L:\ """,
                @"L:\",
                mount =>
                {
                    foreach (var volume in NtfsVolumes)
                    {
                        var root = $@"L:\{volume}";
                        foreach (var item in Expected(volume))
                        {
                            var path = item.Path.Length == 0 ? root : Path.Combine(root, item.Path);
                            if (item.Hidden)
                            {
                                Assert.IsFalse(File.Exists(path) || Directory.Exists(path), $"{path}: an online-only placeholder is served");
                                continue;
                            }

                            if (item.IsFolder)
                            {
                                Assert.IsTrue(Directory.Exists(path), $"{path}: folder missing");
                            }
                            else
                            {
                                Assert.AreEqual(item.Size, new FileInfo(path).Length, $"{path}: size");
                                Assert.AreEqual(item.ExpectedSha256, Sha256(path), $"{path}: content");
                            }

                            var streams = FindStreams(path);
                            var expectedNames = (item.Streams ?? []).Select(stream => $":{stream.Name}:$DATA").ToList();
                            if (!item.IsFolder) expectedNames.Add("::$DATA");
                            CollectionAssert.AreEquivalent(expectedNames, streams.Keys.ToList(), $"{path}: the streams dir /r lists");
                            foreach (var stream in item.Streams ?? [])
                            {
                                Assert.AreEqual(stream.Size, streams[$":{stream.Name}:$DATA"], $"{path}:{stream.Name}: listed size");
                                Assert.AreEqual(stream.Sha256, Sha256($"{path}:{stream.Name}"), $"{path}:{stream.Name}: content");
                            }
                        }
                    }

                    foreach (var (path, sha256) in ExpectedExt4())
                    {
                        Assert.AreEqual(sha256, Sha256($@"L:\sda4\{path}"), $"sda4: {path}");
                    }

                    //Windows lists none of the Cloud Files platform's streams inside a sync root (checked above: the
                    //manifest has none), but a program can still open one by name
                    Assert.IsTrue(File.ReadAllBytes($@"L:\sda2\cloud:{CloudFilesStreams.SyncRootIdentity}").Length > 0,
                        "the sync root's identity stream doesn't open by name");

                    //every name of a WOF file, counted by algorithm in the order of lib7Zip's WofAlgorithm
                    var log = string.Join("\n", mount.Output);
                    foreach (var volume in NtfsVolumes)
                    {
                        var counts = Expected(volume).Where(item => item.Wof != null)
                                         .GroupBy(item => Array.IndexOf(WofOrder, item.Wof))
                                         .OrderBy(group => group.Key)
                                         .Select(group => $"{group.Count():N0} {WofNames[group.Key]}");
                        StringAssert.Contains(log, $"(WOF-compressed, served decompressed: {string.Join(", ", counts)})", $"{volume}: WOF counts");
                    }
                });
        }

        //Each file is written as Windows read it, its streams written back into it (a folder's into the folder); online-only
        //placeholders aren't written. An ext4 name with ':' can't be a file on Windows (it would name a stream of another
        //file), so it's skipped. The file over 4 GiB is left to the mount test.
        [TestMethod, Timeout(TimeoutMs)]
        public void Extract_WritesWhatWindowsReads()
        {
            const string big = "over-4GiB.bin";
            var output = NewTempFolder();
            try
            {
                var result = RunExe(["extract", "--input", Image, "-o", output, "--exclude", big]).AssertSucceeded("extract");
                StringAssert.Contains(result.Stderr, "[sda4] Skipped 3 file(s) whose names contain ':'", "the ext4 names extract can't write");

                foreach (var volume in NtfsVolumes)
                {
                    foreach (var item in Expected(volume))
                    {
                        var path = item.Path.Length == 0 ? Path.Combine(output, volume) : Path.Combine(output, volume, item.Path);
                        if (item.Hidden || item.Path.EndsWith(big, StringComparison.Ordinal))
                        {
                            Assert.IsFalse(File.Exists(path), $"{path}: written");
                            continue;
                        }
                        if (!item.IsFolder)
                        {
                            Assert.AreEqual(item.ExpectedSha256, Sha256(path), $"{path}: content");
                        }
                        foreach (var stream in item.Streams ?? [])
                        {
                            Assert.AreEqual(stream.Sha256, Sha256($"{path}:{stream.Name}"), $"{path}:{stream.Name}: content");
                        }
                    }
                }

                foreach (var (path, sha256) in ExpectedExt4())
                {
                    var target = Path.Combine(output, "sda4", path);
                    if (path.Contains(':'))
                    {
                        Assert.IsFalse(File.Exists(target), $"sda4: {path} written");
                    }
                    else
                    {
                        Assert.AreEqual(sha256, Sha256(target), $"sda4: {path}");
                    }
                }
                Assert.IsFalse(File.Exists(Path.Combine(output, "sda4", "colon")), "'colon:name.txt' was written as a stream of a file 'colon'");

                //a Windows copy leaves the platform's streams behind, as no listing shows them
                Assert.AreEqual(0, FindStreams(Path.Combine(output, "sda2", "cloud")).Count, "the sync root's identity stream was written");
            }
            finally
            {
                TryDeleteFolder(output);
            }
        }

        //sda3 was still mounted when the VM was powered off, so its $LogFile isn't marked clean, and each of its files is
        //checked against the image when the file list is made. Windows had flushed the volume first, so nothing is missing.
        //sda2 was taken offline first, which marks it clean, so it isn't checked.
        [TestMethod, Timeout(TimeoutMs)]
        public void UncleanVolume_IsCheckedAndComplete()
        {
            var cache = NewTempFolder(); //a fresh cache, so the file lists are made: the check runs only then
            try
            {
                var result = RunExe(["list", "--input", Image, "-p", "sda2", "sda3", "--cache-folder", cache]).AssertSucceeded("list");
                StringAssert.Contains(result.Stderr, "[sda3] The volume's $LogFile isn't marked clean");
                StringAssert.Matches(result.Stderr, new Regex(@"\[sda3\] Checked [\d,]+ file\(s\) in [\d.]+s: 0 have data that isn't in the image"));
                Assert.IsFalse(result.Stderr.Contains("[sda2] The volume's $LogFile"), "sda2 is clean, so it isn't checked");
                Assert.IsFalse(result.Stderr.Contains("have data that isn't in this image"), "a file is reported as missing data");
            }
            finally
            {
                TryDeleteFolder(cache);
            }
        }

        static string Sha256(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }

        //FindFirstStreamW's listing (dir /r): stream name ("::$DATA", ":name:$DATA") -> size. A folder with no streams has
        //none.
        static Dictionary<string, long> FindStreams(string path)
        {
            var result = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            var find = FindFirstStreamW(path, 0, out var data, 0);
            if (find == new IntPtr(-1))
            {
                var error = Marshal.GetLastWin32Error();
                if (error == 38) return result; //ERROR_HANDLE_EOF: no streams
                throw new IOException($"FindFirstStreamW failed for {path}: {error}");
            }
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
    }
}
