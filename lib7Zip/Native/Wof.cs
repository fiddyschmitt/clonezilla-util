using System;
using System.IO;

namespace lib7Zip.Native
{
    /// <summary>
    /// WOF (Windows Overlay Filter) compression of an NTFS file, as "compact /exe" and CompactOS apply it. Such a file's
    /// own data stream is sparse (all zeros); its content lives elsewhere. Mirrors lib7zNative's SEVENZIP_WOF_*.
    /// </summary>
    public enum WofState : byte
    {
        /// <summary>Not WOF-compressed.</summary>
        None = 0,

        /// <summary>The content is in the file's "WofCompressedData" stream, and the item stream serves it decompressed.</summary>
        Decompressed = 1,

        /// <summary>Backed by an external .wim file (WIMBoot), so the content isn't in this file system.</summary>
        External = 2,

        /// <summary>WOF in a form lib7zNative can't decode (an unknown version or algorithm, or no WofCompressedData).</summary>
        Unsupported = 3,
    }

    /// <summary>The compression of a <see cref="WofState.Decompressed"/> file. Mirrors SEVENZIP_WOF_XPRESS4K etc.</summary>
    public enum WofAlgorithm : byte
    {
        Xpress4K = 0,
        Lzx = 1,
        Xpress8K = 2,
        Xpress16K = 3,
    }

    /// <summary>
    /// lib7zNative's decoder for WOF-compressed files, on its own: serves a file's content from the bytes of its
    /// "WofCompressedData" stream. <see cref="SevenZipNativeArchive"/> applies it to the WOF files of an NTFS volume by
    /// itself; this exists so the decoder can be tested without an NTFS image holding such files.
    /// </summary>
    public static class WofDecoder
    {
        /// <param name="compressed">The WofCompressedData stream: its chunk table, then its chunks.</param>
        /// <param name="size">The file's size, decompressed.</param>
        public static Stream Open(Stream compressed, long size, WofAlgorithm algorithm)
        {
            var callbacks = new HostStreamCallbacks(compressed, 1 << 16);
            var cb = callbacks.Callbacks;
            int hr = SevenZipNativeInterop.SevenZip_OpenWofStream(in cb, IntPtr.Zero, (ulong)compressed.Length, (ulong)size, (uint)algorithm, out ItemStreamHandle handle);
            if (hr != 0 || handle.IsInvalid)
            {
                handle.Dispose();
                throw new IOException($"lib7zNative SevenZip_OpenWofStream failed: 0x{hr:X8}");
            }
            return new NativeItemStream(handle, size, null, callbacks);
        }
    }
}
