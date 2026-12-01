using Windows.Win32;
using Windows.Win32.Foundation;

namespace libCommon
{
    public static class VolumeFeatures
    {
        const uint FILE_NAMED_STREAMS = 0x00040000;

        /// <summary>
        /// True when the volume holding <paramref name="path"/> (an existing file or folder) keeps alternate data streams:
        /// NTFS and ReFS do, FAT and exFAT don't. False when it can't be told.
        /// </summary>
        public static unsafe bool SupportsNamedStreams(string path)
        {
            try
            {
                //the volume's mount point ("C:\", or a folder a volume is mounted on) is never longer than the path itself
                var volumePath = new char[path.Length + 2];
                uint flags = 0;
                fixed (char* pathChars = path)
                fixed (char* volumePathChars = volumePath)
                {
                    if (!PInvoke.GetVolumePathName(pathChars, volumePathChars, (uint)volumePath.Length)) return false;
                    if (!PInvoke.GetVolumeInformation(volumePathChars, default(PWSTR), 0, null, null, &flags, default(PWSTR), 0)) return false;
                }
                return (flags & FILE_NAMED_STREAMS) != 0;
            }
            catch
            {
                return false;
            }
        }
    }
}
