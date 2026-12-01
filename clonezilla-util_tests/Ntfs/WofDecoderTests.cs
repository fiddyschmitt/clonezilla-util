using lib7Zip.Native;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;

namespace clonezilla_util_tests.Ntfs
{
    /// <summary>
    /// lib7zNative's decoder for WOF-compressed files, fed WofCompressedData streams built here. The chunks are XPRESS
    /// Huffman made by Windows' own compressor (RtlCompressBuffer's LZ77+Huffman, the format WOF's XPRESS algorithms use),
    /// laid out with WOF's chunk table. LZX can't be covered this way, as Windows has no LZX compressor API; it was
    /// checked against real WOF-compressed files instead.
    /// </summary>
    [TestClass]
    public class WofDecoderTests
    {
        const ushort COMPRESSION_FORMAT_XPRESS_HUFF = 4;
        const ushort COMPRESSION_ENGINE_MAXIMUM = 0x100;

        [DllImport("ntdll.dll")]
        static extern int RtlGetCompressionWorkSpaceSize(ushort format, out uint bufferWorkSpaceSize, out uint fragmentWorkSpaceSize);

        [DllImport("ntdll.dll")]
        static extern int RtlCompressBuffer(ushort format, byte[] uncompressed, uint uncompressedSize, byte[] compressed,
            uint compressedSize, uint uncompressedChunkSize, out uint finalCompressedSize, byte[] workSpace);

        //A chunk compressed with XPRESS Huffman, or null if compressing doesn't make it smaller (WOF then stores it raw).
        static byte[]? XpressCompress(byte[] chunk)
        {
            const ushort format = COMPRESSION_FORMAT_XPRESS_HUFF | COMPRESSION_ENGINE_MAXIMUM;
            Assert.AreEqual(0, RtlGetCompressionWorkSpaceSize(format, out uint workSpaceSize, out _));
            var workSpace = new byte[workSpaceSize];
            var output = new byte[chunk.Length + 1024];
            var status = RtlCompressBuffer(format, chunk, (uint)chunk.Length, output, (uint)output.Length, 4096, out uint compressedSize, workSpace);
            if (status != 0) return null;
            if (compressedSize >= chunk.Length) return null;
            return output.AsSpan(0, (int)compressedSize).ToArray();
        }

        //WofCompressedData for 'content': a table with each chunk's start (after the first) relative to the table's end,
        //then the chunks.
        static byte[] BuildWofCompressedData(byte[] content, int chunkSize, out int rawChunks, out int compressedChunks)
        {
            rawChunks = compressedChunks = 0;
            var numChunks = (content.Length + chunkSize - 1) / chunkSize;
            using var data = new MemoryStream();
            var starts = new long[numChunks];
            for (int i = 0; i < numChunks; i++)
            {
                starts[i] = data.Length;
                var chunk = content.AsSpan(i * chunkSize, Math.Min(chunkSize, content.Length - i * chunkSize)).ToArray();
                var compressed = XpressCompress(chunk);
                if (compressed == null) rawChunks++; else compressedChunks++;
                data.Write(compressed ?? chunk);
            }
            using var result = new MemoryStream();
            var entry = new byte[4];
            for (int i = 1; i < numChunks; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(entry, (uint)starts[i]);
                result.Write(entry);
            }
            data.Position = 0;
            data.CopyTo(result);
            return result.ToArray();
        }

        //Compressible text broken up by runs of random bytes, so some chunks compress and some are stored raw.
        static byte[] MakeContent(int size, int seed)
        {
            var rng = new Random(seed);
            var content = new byte[size];
            var text = "The quick brown fox jumps over the lazy dog. Pack my box with five dozen liquor jugs. "u8;
            for (int pos = 0; pos < size;)
            {
                var run = Math.Min(size - pos, rng.Next(1, 20000));
                if (rng.Next(3) == 0)
                    rng.NextBytes(content.AsSpan(pos, run));
                else
                    for (int i = 0; i < run; i++) content[pos + i] = text[(pos + i) % text.Length];
                pos += run;
            }
            return content;
        }

        static byte[] ReadAt(Stream stream, long offset, int count)
        {
            stream.Seek(offset, SeekOrigin.Begin);
            var buffer = new byte[count];
            var total = 0;
            while (total < count)
            {
                var n = stream.Read(buffer, total, count - total);
                if (n == 0) break;
                total += n;
            }
            return buffer.AsSpan(0, total).ToArray();
        }

        [TestMethod]
        [DataRow(WofAlgorithm.Xpress4K, 4096)]
        [DataRow(WofAlgorithm.Xpress8K, 8192)]
        [DataRow(WofAlgorithm.Xpress16K, 16384)]
        public void Xpress_ServesTheContent(WofAlgorithm algorithm, int chunkSize)
        {
            //a partial last chunk, an exact number of chunks, a single chunk, and one byte
            foreach (var size in new[] { chunkSize * 40 + 1234, chunkSize * 40, chunkSize - 1, 1 })
            {
                var content = MakeContent(size, seed: size);
                var packed = BuildWofCompressedData(content, chunkSize, out var rawChunks, out var compressedChunks);
                if (size > chunkSize * 10)
                    Assert.IsTrue(rawChunks > 0 && compressedChunks > 0, $"want both raw and compressed chunks; got {rawChunks} raw, {compressedChunks} compressed");

                using var wof = WofDecoder.Open(new MemoryStream(packed), size, algorithm);
                Assert.AreEqual(size, wof.Length);
                CollectionAssert.AreEqual(content, ReadAt(wof, 0, size + 100), $"whole file, size {size}");

                //reads at random places and of random lengths, many of them across chunk boundaries
                var rng = new Random(size);
                for (int i = 0; i < 300; i++)
                {
                    var offset = rng.Next(size);
                    var count = rng.Next(1, Math.Min(size - offset, chunkSize * 3) + 1);
                    CollectionAssert.AreEqual(content.AsSpan(offset, count).ToArray(), ReadAt(wof, offset, count), $"size {size}, {count} bytes at {offset}");
                }

                Assert.AreEqual(0, ReadAt(wof, size, 10).Length, "reading at the end");
                Assert.AreEqual(0, ReadAt(wof, size + 12345, 10).Length, "reading past the end");
            }
        }

        [TestMethod]
        public void EmptyFile_ReadsNothing()
        {
            using var wof = WofDecoder.Open(new MemoryStream(), 0, WofAlgorithm.Xpress4K);
            Assert.AreEqual(0, ReadAt(wof, 0, 10).Length);
        }

        /// <summary>
        /// A WofCompressedData stream generated on the fly, whose chunks are all stored raw: its table, then the content
        /// itself. Lets a file of more than 4 GiB be tested without holding it.
        /// </summary>
        sealed class RawChunksWofStream(long size, int chunkSize) : Stream
        {
            readonly long numChunks = (size + chunkSize - 1) / chunkSize;
            long TableSize => (numChunks - 1) * 8;   //a file of 4 GiB or more has 8-byte entries

            public static byte ContentAt(long position) => (byte)((position * 31) ^ (position >> 13));

            public override long Length => TableSize + size;
            public override long Position { get; set; }
            public override bool CanRead => true;
            public override bool CanSeek => true;
            public override bool CanWrite => false;

            public override int Read(byte[] buffer, int offset, int count)
            {
                var n = (int)Math.Max(0, Math.Min(count, Length - Position));
                for (int i = 0; i < n; i++)
                {
                    var pos = Position + i;
                    if (pos < TableSize)
                    {
                        //entry k is chunk k + 1's start: (k + 1) * chunkSize, little-endian
                        var entry = (pos / 8 + 1) * chunkSize;
                        buffer[offset + i] = (byte)(entry >> (int)(8 * (pos % 8)));
                    }
                    else
                        buffer[offset + i] = ContentAt(pos - TableSize);
                }
                Position += n;
                return n;
            }

            public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => Position + offset,
                _ => Length + offset,
            };

            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }

        [TestMethod]
        public void FileOf4GiBOrMore_UsesEightByteTableEntries()
        {
            const int chunkSize = 4096;
            const long size = (4L << 30) + 3 * chunkSize + 100;
            using var packed = new RawChunksWofStream(size, chunkSize);
            using var wof = WofDecoder.Open(packed, size, WofAlgorithm.Xpress4K);

            foreach (var offset in new[] { 0L, chunkSize - 10L, (4L << 30) - 5000, (4L << 30) - 10, (4L << 30) + chunkSize + 7, size - 300 })
            {
                var got = ReadAt(wof, offset, 9000);
                var want = (int)Math.Min(9000, size - offset);
                Assert.AreEqual(want, got.Length, $"bytes read at {offset}");
                for (int i = 0; i < got.Length; i++)
                    if (got[i] != RawChunksWofStream.ContentAt(offset + i))
                        Assert.Fail($"byte {offset + i} is {got[i]}, want {RawChunksWofStream.ContentAt(offset + i)}");
            }
        }

        [TestMethod]
        public void BadChunkTable_FailsTheRead()
        {
            const int chunkSize = 4096;
            var content = MakeContent(chunkSize * 6, seed: 7);
            var packed = BuildWofCompressedData(content, chunkSize, out _, out _);
            //entry 2 (chunk 3's start) before entry 1 (chunk 2's start)
            BinaryPrimitives.WriteUInt32LittleEndian(packed.AsSpan(8), BinaryPrimitives.ReadUInt32LittleEndian(packed.AsSpan(4)) - 1);

            using var wof = WofDecoder.Open(new MemoryStream(packed), content.Length, WofAlgorithm.Xpress4K);
            CollectionAssert.AreEqual(content.AsSpan(0, 100).ToArray(), ReadAt(wof, 0, 100), "chunk 0 doesn't need the bad entry");
            Assert.ThrowsExactly<IOException>(() => ReadAt(wof, chunkSize * 2 + 5, 100));
        }

        [TestMethod]
        public void TableLongerThanTheStream_FailsToOpen()
        {
            //a 1 MiB file has 255 table entries (1020 bytes); give it 100 bytes
            Assert.ThrowsExactly<IOException>(() => WofDecoder.Open(new MemoryStream(new byte[100]), 1 << 20, WofAlgorithm.Xpress4K));
        }

        [TestMethod]
        public void UnknownAlgorithm_FailsToOpen()
        {
            Assert.ThrowsExactly<IOException>(() => WofDecoder.Open(new MemoryStream(new byte[100]), 50, (WofAlgorithm)7));
        }
    }
}
