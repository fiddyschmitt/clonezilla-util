using libCommon;
using libCommon.Streams;
using System;
using System.IO;
using System.Linq;

namespace clonezilla_util_tests.Extract
{
    /// <summary>
    /// extract writes each file, and each of its alternate data streams, whole or not at all. A file whose content failed
    /// to read used to leave an empty or cut-short file behind, which looked extracted. Fast and in-process: no exe, no
    /// test assets.
    /// </summary>
    [TestClass]
    public class WholeFileWriteTests
    {
        const int Size = 3 << 20;          //several reads of the buffer below
        const int BufferSize = 1 << 20;

        string folder = "";

        [TestInitialize]
        public void Init()
        {
            folder = Path.Combine(Path.GetTempPath(), "clonezilla-util-tests", nameof(WholeFileWriteTests), Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
        }

        [TestCleanup]
        public void Cleanup()
        {
            try { Directory.Delete(folder, true); } catch { }
        }

        //Serves 'length' bytes of a pattern, but throws once it reaches 'failAt', as an item stream does on a read error
        sealed class Source(long length, long failAt = long.MaxValue) : Stream
        {
            long position;

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (position >= failAt) throw new IOException("read error (test)");
                var n = (int)Math.Min(count, Math.Min(length, failAt) - position);
                for (var i = 0; i < n; i++) buffer[offset + i] = Pattern(position + i);
                position += n;
                return n;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => length;
            public override long Position { get => position; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        static byte Pattern(long position) => (byte)(position * 7 + (position >> 12));

        static void AssertPattern(byte[] content, int length)
        {
            Assert.AreEqual(length, content.Length);
            for (var i = 0; i < content.Length; i++)
                if (content[i] != Pattern(i)) Assert.Fail($"byte {i} is {content[i]}, not {Pattern(i)}");
        }

        string[] FolderContents() => Directory.GetFileSystemEntries(folder).Select(Path.GetFileName).ToArray()!;

        [TestMethod]
        public void ACompleteCopy_IsWritten_AndLeavesNoTemporaryFile()
        {
            var destination = Path.Combine(folder, "file.bin");
            StreamUtility.CopyToFileWhole(new Source(Size), destination, BufferSize);

            AssertPattern(File.ReadAllBytes(destination), Size);
            CollectionAssert.AreEqual(new[] { "file.bin" }, FolderContents());
        }

        [TestMethod]
        public void AnEmptyFile_IsWritten()
        {
            var destination = Path.Combine(folder, "empty.bin");
            StreamUtility.CopyToFileWhole(new Source(0), destination, BufferSize);

            Assert.AreEqual(0, new FileInfo(destination).Length);
            CollectionAssert.AreEqual(new[] { "empty.bin" }, FolderContents());
        }

        [TestMethod]
        public void ACopyThatFailsPartway_LeavesNothing()
        {
            var destination = Path.Combine(folder, "file.bin");
            Assert.ThrowsExactly<IOException>(() => StreamUtility.CopyToFileWhole(new Source(Size, failAt: Size / 2), destination, BufferSize));

            Assert.IsFalse(File.Exists(destination));
            Assert.AreEqual(0, FolderContents().Length, string.Join(", ", FolderContents()));
        }

        [TestMethod]
        public void ACopyThatFailsOnItsFirstRead_LeavesNothing()
        {
            var destination = Path.Combine(folder, "file.bin");
            Assert.ThrowsExactly<IOException>(() => StreamUtility.CopyToFileWhole(new Source(Size, failAt: 0), destination, BufferSize));

            Assert.AreEqual(0, FolderContents().Length, string.Join(", ", FolderContents()));
        }

        [TestMethod]
        public void AFailedCopy_KeepsTheFileAlreadyThere()
        {
            var destination = Path.Combine(folder, "file.bin");
            File.WriteAllText(destination, "from an earlier extract");

            Assert.ThrowsExactly<IOException>(() => StreamUtility.CopyToFileWhole(new Source(Size, failAt: Size / 2), destination, BufferSize));

            Assert.AreEqual("from an earlier extract", File.ReadAllText(destination));
            CollectionAssert.AreEqual(new[] { "file.bin" }, FolderContents());
        }

        [TestMethod]
        public void ACompleteCopy_ReplacesTheFileAlreadyThere()
        {
            var destination = Path.Combine(folder, "file.bin");
            File.WriteAllText(destination, "from an earlier extract");

            StreamUtility.CopyToFileWhole(new Source(Size), destination, BufferSize);

            AssertPattern(File.ReadAllBytes(destination), Size);
            CollectionAssert.AreEqual(new[] { "file.bin" }, FolderContents());
        }

        //True if the alternate data stream exists. (File.Exists can't tell for a folder's stream: it reports a folder.)
        static bool StreamExists(string streamPath)
        {
            try
            {
                using var _ = new FileStream(streamPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return true;
            }
            catch (FileNotFoundException) { return false; }
        }

        void RequireNamedStreams()
        {
            if (!VolumeFeatures.SupportsNamedStreams(folder)) Assert.Inconclusive($"The temp folder's volume has no alternate data streams: {folder}");
        }

        [TestMethod]
        [DataRow(false, DisplayName = "on a file")]
        [DataRow(true, DisplayName = "on a folder")]
        public void AStream_IsWrittenWhole(bool onFolder)
        {
            RequireNamedStreams();
            var host = Path.Combine(folder, onFolder ? "folder" : "file.txt");
            if (onFolder) Directory.CreateDirectory(host); else File.WriteAllText(host, "content");

            StreamUtility.CopyToStreamWhole(new Source(Size), host + ":name", BufferSize);

            AssertPattern(File.ReadAllBytes(host + ":name"), Size);
            if (!onFolder) Assert.AreEqual("content", File.ReadAllText(host));
        }

        [TestMethod]
        [DataRow(false, DisplayName = "on a file")]
        [DataRow(true, DisplayName = "on a folder")]
        public void AStreamThatFailsPartway_LeavesNoStream(bool onFolder)
        {
            RequireNamedStreams();
            var host = Path.Combine(folder, onFolder ? "folder" : "file.txt");
            if (onFolder) Directory.CreateDirectory(host); else File.WriteAllText(host, "content");

            Assert.ThrowsExactly<IOException>(() => StreamUtility.CopyToStreamWhole(new Source(Size, failAt: Size / 2), host + ":name", BufferSize));

            Assert.IsFalse(StreamExists(host + ":name"), "the cut-short stream is still there");
            Assert.IsTrue(onFolder ? Directory.Exists(host) : File.Exists(host), "the stream's file or folder went too");
            if (!onFolder) Assert.AreEqual("content", File.ReadAllText(host));
        }
    }
}
