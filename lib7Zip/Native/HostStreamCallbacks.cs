using System;
using System.IO;
using System.Runtime.InteropServices;
using static lib7Zip.Native.SevenZipNativeInterop;

namespace lib7Zip.Native
{
    /// <summary>
    /// The read and seek callbacks through which lib7zNative reads a .NET stream. Their delegates are handed to native
    /// code as function pointers, so this object must stay reachable for as long as native code can call them.
    /// </summary>
    internal sealed class HostStreamCallbacks
    {
        readonly Stream stream;
        readonly ReadFn readFn;
        readonly SeekFn seekFn;
        readonly byte[] readScratch;

        public HostStreamCallbacks(Stream stream, int scratchSize)
        {
            this.stream = stream;
            readScratch = new byte[scratchSize];
            readFn = Read;
            seekFn = Seek;
        }

        public InStreamCallbacks Callbacks => new() { Read = readFn, Seek = seekFn };

        int Read(IntPtr ctx, IntPtr buf, uint size, out uint processed)
        {
            processed = 0;
            try
            {
                if (size == 0) return 0;
                int toRead = (int)Math.Min(size, (uint)readScratch.Length);
                int n = stream.Read(readScratch, 0, toRead);
                if (n > 0) Marshal.Copy(readScratch, 0, buf, n);
                processed = (uint)n;
                return 0;
            }
            catch (Exception ex) { Serilog.Log.Error(ex, $"lib7zNative Read callback threw (size={size})"); return unchecked((int)0x80004005); } // E_FAIL
        }

        int Seek(IntPtr ctx, long offset, uint origin, out ulong newPosition)
        {
            newPosition = 0;
            try
            {
                var so = origin == 0 ? SeekOrigin.Begin : origin == 1 ? SeekOrigin.Current : SeekOrigin.End;
                newPosition = (ulong)stream.Seek(offset, so);
                return 0;
            }
            catch (Exception ex) { Serilog.Log.Error(ex, $"lib7zNative Seek callback threw (offset={offset}, origin={origin})"); return unchecked((int)0x80004005); }
        }
    }
}
