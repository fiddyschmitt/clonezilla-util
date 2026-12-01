using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using static lib7Zip.Native.SevenZipNativeInterop;

namespace lib7Zip.Native
{
    public sealed class NativeArchiveEntry
    {
        public uint Index;
        public string Path = "";
        public bool IsDir;
        public bool IsAltStream;   //an alternate data stream (NTFS "file:stream"); Path is the host's path + ':' + its name
        public WofState Wof;   //WOF compression of an NTFS file (compact /exe, CompactOS)
        public WofAlgorithm WofAlgorithm;   //valid only if Wof == WofState.Decompressed
        public bool NotLocal;   //an online-only cloud file (OneDrive Files On-Demand etc.): its content isn't in this file system
        public long? INode;     //for NTFS, the file's MFT record number, an alternate stream's too; null when not reported
        public long Size;
        public long? Offset;   //byte offset within the stream (set for partitions in a drive image)
        public DateTime? Modified;
        public DateTime? Created;
        public DateTime? Accessed;
    }

    /// <summary>
    /// Managed wrapper over lib7zNative: opens a seekable .NET stream as an archive (format
    /// auto-detected), enumerates entries, and extracts a single entry to an output stream.
    /// NOT thread-safe - one instance == one open archive == one underlying stream; pool instances
    /// for concurrency (7-Zip's IInArchive is not reentrant).
    /// </summary>
    public sealed class SevenZipNativeArchive : IDisposable
    {
        readonly Stream stream;
        readonly bool ownsStream;
        readonly ArchiveHandle handle;

        // Their delegates are handed to native code as function pointers and must stay alive for as long as the native
        // archive handle exists.
        readonly HostStreamCallbacks callbacks;

        /// <param name="recursive">true to open nested archives/filesystems "inside" (browse a partition's
        /// files); false to open only the outer container (e.g. enumerate a drive image's partition table).</param>
        public SevenZipNativeArchive(Stream seekableStream, string sevenZipDllPath, bool ownsStream = true, bool recursive = true)
        {
            if (!seekableStream.CanSeek) throw new ArgumentException("Stream must be seekable", nameof(seekableStream));
            stream = seekableStream;
            this.ownsStream = ownsStream;
            callbacks = new HostStreamCallbacks(seekableStream, 1 << 20);

            var cb = callbacks.Callbacks;
            int hr = SevenZip_Open(in cb, IntPtr.Zero, sevenZipDllPath, (byte)(recursive ? 1 : 0), out handle);
            const int S_FALSE = 1;
            if (hr == S_FALSE)
            {
                handle.Dispose();
                throw new NotAnArchiveException(); //the stream has no filesystem/archive 7-Zip recognises (e.g. a raw bios_grub partition)
            }
            if (hr != 0 || handle.IsInvalid)
            {
                handle.Dispose();
                throw new IOException($"lib7zNative SevenZip_Open failed: 0x{hr:X8}");
            }
        }

        public IReadOnlyList<NativeArchiveEntry> GetEntries()
        {
            int hr = SevenZip_GetItemCount(handle, out uint count);
            if (hr != 0) throw new IOException($"lib7zNative GetItemCount failed: 0x{hr:X8}");

            var result = new List<NativeArchiveEntry>((int)count);
            var pathBuf = new char[512];
            for (uint i = 0; i < count; i++)
            {
                hr = SevenZip_GetItem(handle, i, out ItemInfo info, pathBuf, (uint)pathBuf.Length, out uint pathChars);
                if (hr != 0) throw new IOException($"lib7zNative GetItem({i}) failed: 0x{hr:X8}");
                if (pathChars >= pathBuf.Length)
                {
                    pathBuf = new char[pathChars + 1];
                    hr = SevenZip_GetItem(handle, i, out info, pathBuf, (uint)pathBuf.Length, out pathChars);
                    if (hr != 0) throw new IOException($"lib7zNative GetItem({i}) failed: 0x{hr:X8}");
                }
                result.Add(new NativeArchiveEntry
                {
                    Index = i,
                    Path = new string(pathBuf, 0, (int)pathChars),
                    IsDir = info.IsDir != 0,
                    IsAltStream = info.IsAltStream != 0,
                    Wof = (WofState)info.Wof,
                    WofAlgorithm = (WofAlgorithm)info.WofAlgorithm,
                    NotLocal = info.NotLocal != 0,
                    INode = info.HasINode != 0 ? (long)info.INode : null,
                    Size = (long)info.Size,
                    Offset = info.HasOffset != 0 ? info.Offset : null,
                    Modified = FileTimeOrNull(info.ModifiedFileTime),
                    Created = FileTimeOrNull(info.CreatedFileTime),
                    Accessed = FileTimeOrNull(info.AccessedFileTime),
                });
            }
            return result;
        }

        /// <summary>
        /// Opens a single item as a seekable, read-only stream (no extraction, no temp file). Reads
        /// pull data on demand via 7-Zip's IInArchiveGetStream. Only ONE item stream may be open per
        /// archive at a time (it drives this archive's single input stream); the extractor pool ensures
        /// it by lending each worker (one archive) to a single read, which opens an item stream and disposes
        /// it before returning the worker. <paramref name="onDispose"/> runs when the returned stream is
        /// explicitly disposed.
        /// </summary>
        public NativeItemStream OpenItemStream(uint index, long length, Action? onDispose = null)
        {
            int hr = SevenZip_OpenItemStream(handle, index, out ItemStreamHandle itemHandle);
            if (hr != 0 || itemHandle.IsInvalid)
            {
                itemHandle.Dispose();
                throw new IOException($"lib7zNative SevenZip_OpenItemStream({index}) failed: 0x{hr:X8}");
            }
            itemHandle.AttachTo(handle);   //the archive's native close now waits for this item stream (see ItemStreamHandle)
            return new NativeItemStream(itemHandle, length, onDispose, this);
        }

        static DateTime? FileTimeOrNull(long ft)
        {
            if (ft == 0) return null;
            try { return DateTime.FromFileTimeUtc(ft); } catch { return null; }
        }

        public void Dispose()
        {
            handle.Dispose();   //idempotent; deferred while an item stream from this archive is still open
            if (ownsStream) stream.Dispose();
        }
    }
}
