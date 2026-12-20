using libCommon;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace clonezilla_util_tests.Mount
{
    public static class TestUtility
    {
        /// <summary>Mounts with <paramref name="args"/> and checks the content of each expected file, found by its
        /// path within the mount, wherever the exe says the mount is.</summary>
        public static void ConfirmFilesExist(string exeUnderTest, string args, IEnumerable<FileDetails> expectedFiles, TimeSpan? timeout = null)
        {
            WhileMounted(exeUnderTest, args, mount =>
            {
                //Once the exe reports "Mounting complete" its tree is fully built and every file it
                //will ever serve is already visible, so an expected file still MISSING after a short
                //grace is never coming (wrong listing, or a partition that failed to open) - fail
                //immediately, naming it, instead of re-polling for the whole 6-hour ceiling. The
                //ceiling still covers the part that is legitimately slow: copying + hashing large
                //files from a cold mount. (Same two-phase shape as GoldenReferenceQuartet.WaitForMount.)
                var sinceMountComplete = Stopwatch.StartNew();
                var mountExposureGrace = TimeSpan.FromSeconds(60);

                bool allSuccessful;
                do
                {
                    allSuccessful = true;

                    if (mount.Process.HasExited)
                    {
                        Assert.Fail($"The exe under test exited (code {mount.Process.ExitCode}) before all expected files were served.");
                    }

                    foreach (var expectedFile in expectedFiles)
                    {
                        bool fileIsAsExpected = false;
                        var path = mount.PathTo(expectedFile.RelativePath);
                        if (File.Exists(path))
                        {
                            // 13/04/2024: 4 mins
                            //var md5 = libCommon.Utility.CalculateMD5(expectedFile.FullPath);

                            //doesn't support files larger than 2 GB
                            //using var ms = new MemoryStream();
                            //using var fs = File.OpenRead(expectedFile.FullPath);
                            //fs.CopyTo(ms, 10 * 1024 * 1024);


                            //Supports larger than 2GB, but caused MD5 checks to fail
                            //using var fs = File.OpenRead(expectedFile.FullPath);
                            //using var memoryMappedFile = MemoryMappedFile.CreateNew(mapName: null, fs.Length);
                            //using var ms = memoryMappedFile.CreateViewStream();
                            //fs.CopyTo(ms, 10 * 1024 * 1024);

                            // 13/04/2024: 40 seconds
                            using var virtualFile = File.OpenRead(path);
                            using var tempFile = File.Create(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), 4096, FileOptions.DeleteOnClose);

                            if (expectedFile.LengthForMd5 == null)
                            {
                                virtualFile.CopyTo(tempFile);
                            }
                            else
                            {
                                virtualFile.CopyTo(tempFile, expectedFile.LengthForMd5.Value, Buffers.ARBITRARY_MEDIUM_SIZE_BUFFER);
                            }
                            var md5 = Utility.CalculateMD5(tempFile);

                            var md5Match = md5.Equals(expectedFile.MD5);
                            Assert.IsTrue(md5Match, $"MD5 mismatch for {path}: expected {expectedFile.MD5}, computed {md5}");

                            fileIsAsExpected = true;
                        }

                        if (!fileIsAsExpected)
                        {
                            allSuccessful = false;
                            break;
                        }
                    };

                    if (allSuccessful)
                    {
                        break;
                    }

                    var firstMissing = expectedFiles.Select(f => mount.PathTo(f.RelativePath)).FirstOrDefault(expected => !File.Exists(expected));
                    if (firstMissing != null && sinceMountComplete.Elapsed > mountExposureGrace)
                    {
                        Assert.Fail($"The exe reported 'Mounting complete' but '{firstMissing}' is still absent after {mountExposureGrace.TotalSeconds:N0}s. "
                                  + "A file missing after mount completion will never appear - check the exe log (logs\\clonezilla-util-*.log beside the exe under test) for a partition that failed to open or a listing error.");
                    }
                    if (mount.SinceLaunch.Elapsed > mount.MaxWait)
                    {
                        Assert.Fail($"Timed out after {mount.SinceLaunch.Elapsed} waiting for the expected files to be served. First missing: {firstMissing ?? "(all exist)"}");
                    }

                    Thread.Sleep(1000);
                } while (!allSuccessful);
            }, timeout);
        }

        /// <summary>The exe while its mount is up: handed to the check a test runs against the live mount. <see cref="Root"/>
        /// is where the exe said the mount is, ending in a backslash: a drive letter's root, a folder, or an SMB share's
        /// network path; empty when it said the share is served but not mounted on this machine. <see cref="Output"/>
        /// collects every line it writes, stdout and stderr, as they arrive.</summary>
        public sealed record LiveMount(Process Process, Stopwatch SinceLaunch, TimeSpan MaxWait, ConcurrentQueue<string> Output, string Root)
        {
            /// <summary>The full path of something in the mount, from its path within it ("sda1" + a backslash + "file.txt").</summary>
            public string PathTo(string relativePath)
            {
                if (Root.Length == 0) Assert.Fail("The exe did not say where the mount is, so nothing in it can be named.");
                return Root + relativePath;
            }

            /// <summary>Waits for a line containing <paramref name="text"/>; fails the test if none arrives in time.</summary>
            public void WaitForOutput(string text, TimeSpan timeout)
            {
                var waited = Stopwatch.StartNew();
                while (!Output.Any(line => line.Contains(text)))
                {
                    if (waited.Elapsed > timeout) Assert.Fail($"The exe did not print '{text}' within {timeout}.");
                    Thread.Sleep(250);
                }
            }
        }

        /// <summary>
        /// Runs a mount verb (<paramref name="args"/>, plus --no-explorer), waits for the exe's own "Mounting complete",
        /// which says where the mount is, then runs <paramref name="whileMounted"/> against the live mount. However
        /// that ends, the exe is killed. A mount at a drive letter is then waited out, so the next test finds the letter
        /// free. A mount at an SMB share's network path needs no waiting for: the next one is at another address, and
        /// removes the connection this one left.
        /// <paramref name="environment"/>: variables set for this exe alone.
        /// </summary>
        public static void WhileMounted(string exeUnderTest, string args, Action<LiveMount> whileMounted, TimeSpan? timeout = null,
            IReadOnlyDictionary<string, string>? environment = null)
        {
            var psi = new ProcessStartInfo(exeUnderTest, $"{args} --no-explorer")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                //own the exe's stdio (2026-08-15): stdout is watched for the readiness signal below,
                //and stdin must be redirected AND HELD OPEN because the mount verb exits on stdin EOF
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true
            };
            foreach (var (name, value) in environment ?? new Dictionary<string, string>()) psi.Environment[name] = value;
            var mountingComplete = new ManualResetEventSlim(false);
            var output = new ConcurrentQueue<string>();
            string? mountedAt = null;   //where the exe says the mount is, once it has said so
            var process = Process.Start(psi);
            if (process != null)
            {
                //"Mounting complete" is a log line, which the exe now writes to stderr, so watch BOTH
                //streams for it. Draining both also stops a full pipe buffer from blocking the exe.
                void OnLine(string? line)
                {
                    if (line == null) return;
                    output.Enqueue(line);
                    if (MountProviders.MountedAt(line) is { } root) Volatile.Write(ref mountedAt, root);
                    if (line.Contains("Mounting complete")) mountingComplete.Set();
                }
                process.OutputDataReceived += (_, e) => OnLine(e.Data);
                process.ErrorDataReceived += (_, e) => OnLine(e.Data);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }

            //cold index builds for the large drive images legitimately take hours; this only guards
            //against waiting forever (e.g. the exe's mount was destroyed and the files never appear)
            var maxWait = timeout ?? TimeSpan.FromHours(6);
            var waited = Stopwatch.StartNew();

            //the exe must always be killed - even when an assert or an IO error (e.g. the mount
            //vanishing mid-copy) throws - or it lingers, holding GBs and its Dokan mounts (2026-07-17)
            try
            {
                //Gate on the exe's OWN "Mounting complete" before checking anything. Without this, a
                //stale mount left at the same drive letter by an earlier crashed/timed-out test can
                //satisfy the file checks while OUR exe dies behind the scenes ("a live volume already
                //answers at this mount point") - the 2026-08-15 warm run false-passed several tests
                //exactly that way.
                while (!mountingComplete.IsSet)
                {
                    if (process?.HasExited ?? true)
                    {
                        Assert.Fail($"The exe under test exited (code {(process != null ? process.ExitCode.ToString() : "unknown")}) before the mount appeared. (A leftover mount squatting on the drive letter produces exit code 5: 'a live volume already answers at this mount point'.)");
                    }
                    if (waited.Elapsed > maxWait)
                    {
                        Assert.Fail($"Timed out after {waited.Elapsed} waiting for the exe to report 'Mounting complete'.");
                    }
                    Thread.Sleep(1000);
                }

                whileMounted(new LiveMount(process!, waited, maxWait, output, Volatile.Read(ref mountedAt) ?? ""));
            }
            finally
            {
                try
                {
                    process?.Kill();
                    process?.WaitForExit();
                }
                catch
                {
                    //the process may already have exited
                }

                if (Volatile.Read(ref mountedAt) is { } root && MountProviders.IsDriveLetter(root)) WaitForMountGone(root, TimeSpan.FromSeconds(90));
            }
        }

        //Waits for a killed mount to disappear. Dokan tears a mount down asynchronously after its process dies, so
        //a test that returns at once can leave the next test a drive letter that still answers, and that test's
        //mount then refuses it ("a live volume already answers at this mount point") (gh review F57).
        public static void WaitForMountGone(string path, TimeSpan maxWait)
        {
            var waited = Stopwatch.StartNew();
            while (Directory.Exists(path) && waited.Elapsed < maxWait)
            {
                Thread.Sleep(250);
            }
            //not fatal if it lingers - the "Mounting complete" gate protects the next mount -
            //but note it, because a stuck letter usually means an orphaned mount process
            if (Directory.Exists(path))
            {
                Console.WriteLine($"warning: {path} still present after {maxWait} - stale mount?");
            }
        }

        /// <summary>A file a mount is expected to serve: its path within the mount, and the MD5 of its content (or of
        /// its first <see cref="LengthForMd5"/> bytes).</summary>
        public class FileDetails(string relativePath, string md5, long? lengthForMd5 = null)
        {
            public string RelativePath = relativePath;
            public string MD5 = md5;
            public long? LengthForMd5 = lengthForMd5;
        }
    }
}
